//! Pure cross-platform auto-update domain logic for **DLAND**.
//!
//! Zero Win32/GUI dependencies and zero extra external crates:
//! - SemVer 2.0.0 parsing and comparison
//! - Strict HTTPS URL & redirect allowlist for `Lightofwang/Dland` GitHub Releases
//! - GitHub Releases API JSON parsing, release note summarization, and asset selection
//! - Pure Rust FIPS 180-4 SHA-256 hashing and `SHA256SUMS.txt` verification
//! - Windows PE (`MZ` + `PE\0\0`) header validation
//! - Serializable update state machine (`UpdateSnapshot`) and auto-check scheduling
//! - Safe Windows installer & portable self-update `.cmd` script generation

use std::cmp::Ordering;
use std::fs::File;
use std::io::{self, Read};
use std::path::Path;

use serde::{Deserialize, Serialize};
use thiserror::Error;

use crate::config::AppConfig;

/// Canonical GitHub repository owner/name.
pub const GITHUB_REPO_OWNER: &str = "Lightofwang";
pub const GITHUB_REPO_NAME: &str = "Dland";

/// Official GitHub Releases latest API endpoint.
pub const GITHUB_LATEST_RELEASE_API_URL: &str =
    "https://api.github.com/repos/Lightofwang/Dland/releases/latest";

/// Official GitHub Releases landing page (fallback when a release URL is absent).
pub const GITHUB_RELEASES_PAGE_URL: &str = "https://github.com/Lightofwang/Dland/releases";

/// Delay after application startup before running the first automatic update check (15 seconds).
pub const STARTUP_UPDATE_CHECK_DELAY_MS: u32 = 15_000;

/// Minimum interval between automatic background update checks (24 hours).
pub const AUTO_UPDATE_CHECK_INTERVAL_SECS: i64 = 24 * 60 * 60;

/// Maximum permitted size for a downloaded update binary (64 MiB).
pub const MAX_UPDATE_DOWNLOAD_BYTES: u64 = 64 * 1024 * 1024;

/// Maximum HTTP redirect hops permitted while downloading a release asset.
pub const MAX_UPDATE_REDIRECTS: usize = 5;

/// Inno Setup uninstall registry subkey for DLAND (matches `assets/installer.iss` `AppId`).
pub const INNO_UNINSTALL_REG_SUBKEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Uninstall\{9F3B27F1-4D8C-4D9A-9D84-3A61E841D7A2}_is1";

/// Allowed download hosts for official GitHub Release assets and redirects.
const ALLOWED_DOWNLOAD_HOSTS: &[&str] = &[
    "github.com",
    "objects.githubusercontent.com",
    "release-assets.githubusercontent.com",
    "github-releases.githubusercontent.com",
];

#[derive(Debug, Error, Clone, PartialEq, Eq)]
pub enum UpdateError {
    #[error("invalid version string: {0}")]
    InvalidVersion(String),
    #[error("invalid or untrusted URL: {0}")]
    UntrustedUrl(String),
    #[error("failed to parse GitHub release JSON: {0}")]
    InvalidReleaseJson(String),
    #[error("release is a draft and cannot be installed")]
    DraftRelease,
    #[error("no compatible Windows x64 update asset found in release")]
    NoCompatibleAsset,
    #[error("downloaded file size mismatch or out of bounds: {0}")]
    InvalidFileSize(String),
    #[error("downloaded file is not a valid Windows executable: {0}")]
    InvalidPeHeader(String),
    #[error("SHA-256 checksum mismatch (expected {expected}, got {actual})")]
    ChecksumMismatch { expected: String, actual: String },
    #[error("unsafe path for update script: {0}")]
    UnsafePath(String),
    #[error("I/O error: {0}")]
    Io(String),
}

impl From<io::Error> for UpdateError {
    fn from(value: io::Error) -> Self {
        Self::Io(value.to_string())
    }
}

/// Prerelease identifier per SemVer 2.0.0.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PrereleaseId {
    Numeric(u64),
    AlphaNum(String),
}

impl Ord for PrereleaseId {
    fn cmp(&self, other: &Self) -> Ordering {
        match (self, other) {
            (Self::Numeric(a), Self::Numeric(b)) => a.cmp(b),
            // SemVer 2.0.0 §11.4.3: numeric identifiers always have lower precedence than non-numeric.
            (Self::Numeric(_), Self::AlphaNum(_)) => Ordering::Less,
            (Self::AlphaNum(_), Self::Numeric(_)) => Ordering::Greater,
            (Self::AlphaNum(a), Self::AlphaNum(b)) => a.cmp(b),
        }
    }
}

impl PartialOrd for PrereleaseId {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

/// Parsed SemVer 2.0.0 version (`MAJOR.MINOR.PATCH[-prerelease]`; build metadata ignored in ordering).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SemVer {
    pub major: u64,
    pub minor: u64,
    pub patch: u64,
    pub prerelease: Vec<PrereleaseId>,
}

impl SemVer {
    /// Parses a version string with optional leading `v`/`V` and optional `-prerelease` / `+build`.
    pub fn parse(raw: &str) -> Result<Self, UpdateError> {
        let trimmed = raw.trim();
        let without_v = trimmed
            .strip_prefix('v')
            .or_else(|| trimmed.strip_prefix('V'))
            .unwrap_or(trimmed);
        if without_v.is_empty() {
            return Err(UpdateError::InvalidVersion(raw.to_string()));
        }

        // Strip optional `+build` metadata (ignored for precedence).
        let (before_build, build_opt) = match without_v.split_once('+') {
            Some((a, b)) => (a, Some(b)),
            None => (without_v, None),
        };
        if let Some(build) = build_opt
            && (build.is_empty()
                || build.split('.').any(|seg| {
                    seg.is_empty() || !seg.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-')
                }))
        {
            return Err(UpdateError::InvalidVersion(raw.to_string()));
        }

        let (core, pre_opt) = match before_build.split_once('-') {
            Some((a, b)) => (a, Some(b)),
            None => (before_build, None),
        };

        let mut parts = core.split('.');
        let major_s = parts
            .next()
            .ok_or_else(|| UpdateError::InvalidVersion(raw.to_string()))?;
        let minor_s = parts
            .next()
            .ok_or_else(|| UpdateError::InvalidVersion(raw.to_string()))?;
        let patch_s = parts
            .next()
            .ok_or_else(|| UpdateError::InvalidVersion(raw.to_string()))?;
        if parts.next().is_some() {
            return Err(UpdateError::InvalidVersion(raw.to_string()));
        }

        let parse_num = |s: &str| -> Result<u64, UpdateError> {
            if s.is_empty() || !s.bytes().all(|b| b.is_ascii_digit()) {
                return Err(UpdateError::InvalidVersion(raw.to_string()));
            }
            s.parse::<u64>()
                .map_err(|_| UpdateError::InvalidVersion(raw.to_string()))
        };

        let major = parse_num(major_s)?;
        let minor = parse_num(minor_s)?;
        let patch = parse_num(patch_s)?;

        let mut prerelease = Vec::new();
        if let Some(pre) = pre_opt {
            if pre.is_empty() {
                return Err(UpdateError::InvalidVersion(raw.to_string()));
            }
            for seg in pre.split('.') {
                if seg.is_empty() || !seg.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-') {
                    return Err(UpdateError::InvalidVersion(raw.to_string()));
                }
                if seg.bytes().all(|b| b.is_ascii_digit()) {
                    let n = seg
                        .parse::<u64>()
                        .map_err(|_| UpdateError::InvalidVersion(raw.to_string()))?;
                    prerelease.push(PrereleaseId::Numeric(n));
                } else {
                    prerelease.push(PrereleaseId::AlphaNum(seg.to_string()));
                }
            }
        }

        Ok(Self {
            major,
            minor,
            patch,
            prerelease,
        })
    }

    pub fn is_prerelease(&self) -> bool {
        !self.prerelease.is_empty()
    }
}

impl Ord for SemVer {
    fn cmp(&self, other: &Self) -> Ordering {
        (self.major, self.minor, self.patch)
            .cmp(&(other.major, other.minor, other.patch))
            .then_with(
                || match (self.prerelease.is_empty(), other.prerelease.is_empty()) {
                    (true, true) => Ordering::Equal,
                    // Stable release has higher precedence than a prerelease of the same version.
                    (true, false) => Ordering::Greater,
                    (false, true) => Ordering::Less,
                    (false, false) => self.prerelease.cmp(&other.prerelease),
                },
            )
    }
}

impl PartialOrd for SemVer {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

/// Returns `true` when `candidate` is strictly newer than `current` according to SemVer 2.0.0.
pub fn is_newer_version(current: &str, candidate: &str) -> bool {
    match (SemVer::parse(current), SemVer::parse(candidate)) {
        (Ok(cur), Ok(cand)) => cand > cur,
        _ => false,
    }
}

/// Normalizes a version string by trimming and stripping a single leading `v`/`V`.
pub fn normalize_version_tag(raw: &str) -> Option<String> {
    let trimmed = raw.trim();
    let stripped = trimmed
        .strip_prefix('v')
        .or_else(|| trimmed.strip_prefix('V'))
        .unwrap_or(trimmed);
    SemVer::parse(stripped).ok().map(|_| stripped.to_string())
}

/// Parses an HTTPS URL into `(host_lower, port, path_and_query)` after rejecting control chars,
/// whitespace, fragments, userinfo, non-HTTPS schemes, and non-443 ports.
fn parse_strict_https_443(url: &str) -> Option<(String, String)> {
    if url.is_empty()
        || url.bytes().any(|b| b < 0x20 || b == 0x7F || b == b'#')
        || url.chars().any(char::is_whitespace)
    {
        return None;
    }
    let rest = url.strip_prefix("https://")?;
    let (authority, path_and_query) = match rest.find('/') {
        Some(idx) => (&rest[..idx], &rest[idx..]),
        None => (rest, "/"),
    };
    if authority.is_empty()
        || authority.contains('@')
        || authority.contains('?')
        || authority.contains('\\')
    {
        return None;
    }
    let host = if let Some((h, port_str)) = authority.rsplit_once(':') {
        if port_str != "443" || h.contains(':') {
            return None;
        }
        h
    } else {
        authority
    };
    if host.is_empty() || host.starts_with('.') || host.ends_with('.') || host.contains("..") {
        return None;
    }
    Some((host.to_ascii_lowercase(), path_and_query.to_string()))
}

/// Validates that `url` targets the official `Lightofwang/Dland` GitHub Releases API over HTTPS.
pub fn validate_release_api_url(url: &str) -> Result<(), UpdateError> {
    let Some((host, path)) = parse_strict_https_443(url) else {
        return Err(UpdateError::UntrustedUrl(url.to_string()));
    };
    let expected_prefix = format!("/repos/{GITHUB_REPO_OWNER}/{GITHUB_REPO_NAME}/releases");
    if host == "api.github.com" && path.starts_with(&expected_prefix) {
        Ok(())
    } else {
        Err(UpdateError::UntrustedUrl(url.to_string()))
    }
}

/// Validates that `url` points to the official `Lightofwang/Dland` GitHub Releases web page.
pub fn validate_release_page_url(url: &str) -> Result<(), UpdateError> {
    let Some((host, path)) = parse_strict_https_443(url) else {
        return Err(UpdateError::UntrustedUrl(url.to_string()));
    };
    let expected_prefix = format!("/{GITHUB_REPO_OWNER}/{GITHUB_REPO_NAME}/releases");
    if host == "github.com" && path.starts_with(&expected_prefix) {
        Ok(())
    } else {
        Err(UpdateError::UntrustedUrl(url.to_string()))
    }
}

/// Validates a GitHub Release asset download URL or redirect hop against the strict official
/// HTTPS host/path allowlist.
pub fn validate_download_url(url: &str) -> Result<(), UpdateError> {
    let Some((host, path)) = parse_strict_https_443(url) else {
        return Err(UpdateError::UntrustedUrl(url.to_string()));
    };
    if !ALLOWED_DOWNLOAD_HOSTS.contains(&host.as_str()) {
        return Err(UpdateError::UntrustedUrl(url.to_string()));
    }
    if host == "github.com" {
        let expected_prefix = format!("/{GITHUB_REPO_OWNER}/{GITHUB_REPO_NAME}/releases/download/");
        if !path.starts_with(&expected_prefix) {
            return Err(UpdateError::UntrustedUrl(url.to_string()));
        }
    }
    Ok(())
}

/// Validates an HTTP redirect `Location` URL for release asset downloads.
pub fn validate_redirect_url(url: &str) -> Result<(), UpdateError> {
    validate_download_url(url)
}

/// Installation mode detected for the running `DLAND.exe`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum InstallKind {
    Installer,
    #[default]
    Portable,
}

/// Single asset published under a GitHub Release.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ReleaseAsset {
    pub name: String,
    pub download_url: String,
    pub size: u64,
}

/// Parsed GitHub Release metadata.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ReleaseInfo {
    pub tag_name: String,
    pub version: String,
    pub title: String,
    pub notes_summary: String,
    pub html_url: String,
    pub prerelease: bool,
    pub assets: Vec<ReleaseAsset>,
}

/// Selected primary binary asset plus optional `SHA256SUMS.txt` asset for a release.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SelectedUpdateAssets {
    pub binary: ReleaseAsset,
    pub checksums: Option<ReleaseAsset>,
    pub effective_install_kind: InstallKind,
}

/// Summarizes GitHub Release Markdown notes into a concise, single-paragraph/short-bullet string.
pub fn summarize_release_notes(body: &str, max_chars: usize) -> String {
    let mut lines = Vec::new();
    for raw_line in body.lines() {
        let cleaned = raw_line
            .trim()
            .trim_start_matches('#')
            .trim_start_matches(['-', '*', '•'])
            .trim();
        if cleaned.is_empty()
            || cleaned.starts_with("<!--")
            || cleaned.starts_with("**Full Changelog**")
            || cleaned.starts_with("Full Changelog")
        {
            continue;
        }
        // Strip simple inline markdown emphasis/code ticks.
        let plain: String = cleaned
            .replace("**", "")
            .replace('`', "")
            .split_whitespace()
            .collect::<Vec<_>>()
            .join(" ");
        if !plain.is_empty() {
            lines.push(plain);
        }
        if lines.len() >= 4 {
            break;
        }
    }
    let joined = lines.join(" · ");
    let mut out = String::new();
    for (idx, ch) in joined.chars().enumerate() {
        if idx >= max_chars {
            out.push('…');
            break;
        }
        out.push(ch);
    }
    out
}

/// Parses a GitHub Releases API JSON payload (`releases/latest`) into [`ReleaseInfo`].
pub fn parse_github_release_json(raw_json: &str) -> Result<ReleaseInfo, UpdateError> {
    let val: serde_json::Value = serde_json::from_str(raw_json)
        .map_err(|e| UpdateError::InvalidReleaseJson(e.to_string()))?;

    if val
        .get("draft")
        .and_then(serde_json::Value::as_bool)
        .unwrap_or(false)
    {
        return Err(UpdateError::DraftRelease);
    }

    let tag_name = val
        .get("tag_name")
        .and_then(serde_json::Value::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .ok_or_else(|| UpdateError::InvalidReleaseJson("missing tag_name".into()))?
        .to_string();

    let version = normalize_version_tag(&tag_name)
        .ok_or_else(|| UpdateError::InvalidVersion(tag_name.clone()))?;

    let title = val
        .get("name")
        .and_then(serde_json::Value::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .unwrap_or_else(|| format!("DLAND v{version}"));

    let body = val
        .get("body")
        .and_then(serde_json::Value::as_str)
        .unwrap_or("");
    let notes_summary = summarize_release_notes(body, 220);

    let html_url = val
        .get("html_url")
        .and_then(serde_json::Value::as_str)
        .map(str::trim)
        .filter(|u| validate_release_page_url(u).is_ok())
        .map(str::to_string)
        .unwrap_or_else(|| GITHUB_RELEASES_PAGE_URL.to_string());

    let prerelease = val
        .get("prerelease")
        .and_then(serde_json::Value::as_bool)
        .unwrap_or(false);

    let mut assets = Vec::new();
    if let Some(arr) = val.get("assets").and_then(serde_json::Value::as_array) {
        for item in arr {
            let Some(name) = item
                .get("name")
                .and_then(serde_json::Value::as_str)
                .map(str::trim)
                .filter(|s| !s.is_empty())
            else {
                continue;
            };
            let Some(url) = item
                .get("browser_download_url")
                .and_then(serde_json::Value::as_str)
                .map(str::trim)
                .filter(|u| validate_download_url(u).is_ok())
            else {
                continue;
            };
            let size = item
                .get("size")
                .and_then(serde_json::Value::as_u64)
                .unwrap_or(0);
            assets.push(ReleaseAsset {
                name: name.to_string(),
                download_url: url.to_string(),
                size,
            });
        }
    }

    Ok(ReleaseInfo {
        tag_name,
        version,
        title,
        notes_summary,
        html_url,
        prerelease,
        assets,
    })
}

/// Pure helper determining whether the running executable belongs to an Inno Setup installation
/// or a portable standalone deployment.
pub fn detect_install_kind(
    exe_path: &Path,
    inno_install_location: Option<&Path>,
    has_unins_exe: bool,
) -> InstallKind {
    if has_unins_exe {
        return InstallKind::Installer;
    }
    if let Some(install_dir) = inno_install_location {
        let exe_str = exe_path.to_string_lossy();
        let exe_dir = exe_str
            .rfind(['\\', '/'])
            .map(|idx| &exe_str[..idx])
            .unwrap_or("");
        let a = exe_dir
            .replace('\\', "/")
            .trim_end_matches('/')
            .to_ascii_lowercase();
        let b = install_dir
            .to_string_lossy()
            .replace('\\', "/")
            .trim_end_matches('/')
            .to_ascii_lowercase();
        if !a.is_empty() && a == b {
            return InstallKind::Installer;
        }
    }
    InstallKind::Portable
}

fn is_setup_exe_asset(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    lower.starts_with("dland-") && lower.ends_with("-setup.exe")
}

fn is_standalone_exe_asset(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    lower.starts_with("dland-")
        && lower.ends_with(".exe")
        && !lower.ends_with("-setup.exe")
        && !lower.contains("arm64")
}

fn is_checksum_asset(name: &str) -> bool {
    name.eq_ignore_ascii_case("SHA256SUMS.txt") || name.eq_ignore_ascii_case("SHA256SUMS")
}

/// Selects the best Windows x64 binary asset and optional `SHA256SUMS.txt` asset for `install_kind`.
pub fn select_release_assets(
    release: &ReleaseInfo,
    install_kind: InstallKind,
) -> Result<SelectedUpdateAssets, UpdateError> {
    let setup = release
        .assets
        .iter()
        .find(|a| is_setup_exe_asset(&a.name))
        .cloned();
    let standalone = release
        .assets
        .iter()
        .find(|a| is_standalone_exe_asset(&a.name))
        .cloned();
    let checksums = release
        .assets
        .iter()
        .find(|a| is_checksum_asset(&a.name))
        .cloned();

    let (binary, effective_install_kind) = match install_kind {
        InstallKind::Installer => {
            if let Some(asset) = setup {
                (asset, InstallKind::Installer)
            } else if let Some(asset) = standalone {
                (asset, InstallKind::Portable)
            } else {
                return Err(UpdateError::NoCompatibleAsset);
            }
        }
        InstallKind::Portable => {
            if let Some(asset) = standalone {
                (asset, InstallKind::Portable)
            } else if let Some(asset) = setup {
                (asset, InstallKind::Installer)
            } else {
                return Err(UpdateError::NoCompatibleAsset);
            }
        }
    };

    Ok(SelectedUpdateAssets {
        binary,
        checksums,
        effective_install_kind,
    })
}

/// Parses a `SHA256SUMS.txt` file and returns the expected lowercase 64-hex SHA-256 for `asset_name`.
pub fn parse_sha256sums(content: &str, asset_name: &str) -> Option<String> {
    for raw_line in content.lines() {
        let line = raw_line.trim();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let mut split = line.split_whitespace();
        let hash = split.next()?;
        let file = split.next()?;
        let file = file.strip_prefix('*').unwrap_or(file);
        if hash.len() == 64
            && hash.bytes().all(|b| b.is_ascii_hexdigit())
            && file.eq_ignore_ascii_case(asset_name)
        {
            return Some(hash.to_ascii_lowercase());
        }
    }
    None
}

/// Pure Rust FIPS 180-4 SHA-256 incremental hasher (zero external crate dependencies).
#[derive(Debug, Clone)]
pub struct Sha256 {
    state: [u32; 8],
    buf: [u8; 64],
    buf_len: usize,
    total_len: u64,
}

impl Default for Sha256 {
    fn default() -> Self {
        Self::new()
    }
}

impl Sha256 {
    const INIT: [u32; 8] = [
        0x6a09_e667,
        0xbb67_ae85,
        0x3c6e_f372,
        0xa54f_f53a,
        0x510e_527f,
        0x9b05_688c,
        0x1f83_d9ab,
        0x5be0_cd19,
    ];

    const K: [u32; 64] = [
        0x428a_2f98,
        0x7137_4491,
        0xb5c0_fbcf,
        0xe9b5_dba5,
        0x3956_c25b,
        0x59f1_11f1,
        0x923f_82a4,
        0xab1c_5ed5,
        0xd807_aa98,
        0x1283_5b01,
        0x2431_85be,
        0x550c_7dc3,
        0x72be_5d74,
        0x80de_b1fe,
        0x9bdc_06a7,
        0xc19b_f174,
        0xe49b_69c1,
        0xefbe_4786,
        0x0fc1_9dc6,
        0x240c_a1cc,
        0x2de9_2c6f,
        0x4a74_84aa,
        0x5cb0_a9dc,
        0x76f9_88da,
        0x983e_5152,
        0xa831_c66d,
        0xb003_27c8,
        0xbf59_7fc7,
        0xc6e0_0bf3,
        0xd5a7_9147,
        0x06ca_6351,
        0x1429_2967,
        0x27b7_0a85,
        0x2e1b_2138,
        0x4d2c_6dfc,
        0x5338_0d13,
        0x650a_7354,
        0x766a_0abb,
        0x81c2_c92e,
        0x9272_2c85,
        0xa2bf_e8a1,
        0xa81a_664b,
        0xc24b_8b70,
        0xc76c_51a3,
        0xd192_e819,
        0xd699_0624,
        0xf40e_3585,
        0x106a_a070,
        0x19a4_c116,
        0x1e37_6c08,
        0x2748_774c,
        0x34b0_bcb5,
        0x391c_0cb3,
        0x4ed8_aa4a,
        0x5b9c_ca4f,
        0x682e_6ff3,
        0x748f_82ee,
        0x78a5_636f,
        0x84c8_7814,
        0x8cc7_0208,
        0x90be_fffa,
        0xa450_6ceb,
        0xbef9_a3f7,
        0xc671_78f2,
    ];

    pub const fn new() -> Self {
        Self {
            state: Self::INIT,
            buf: [0u8; 64],
            buf_len: 0,
            total_len: 0,
        }
    }

    pub fn update(&mut self, mut data: &[u8]) {
        self.total_len = self.total_len.wrapping_add(data.len() as u64);

        if self.buf_len > 0 {
            let need = 64 - self.buf_len;
            let take = data.len().min(need);
            self.buf[self.buf_len..self.buf_len + take].copy_from_slice(&data[..take]);
            self.buf_len += take;
            data = &data[take..];
            if self.buf_len == 64 {
                let block = self.buf;
                self.compress(&block);
                self.buf_len = 0;
            }
        }

        while data.len() >= 64 {
            let mut block = [0u8; 64];
            block.copy_from_slice(&data[..64]);
            self.compress(&block);
            data = &data[64..];
        }

        if !data.is_empty() {
            self.buf[..data.len()].copy_from_slice(data);
            self.buf_len = data.len();
        }
    }

    pub fn finalize(mut self) -> [u8; 32] {
        let bit_len = self.total_len.wrapping_mul(8);
        self.buf[self.buf_len] = 0x80;
        self.buf_len += 1;

        if self.buf_len > 56 {
            self.buf[self.buf_len..64].fill(0);
            let block = self.buf;
            self.compress(&block);
            self.buf_len = 0;
        }
        self.buf[self.buf_len..56].fill(0);
        self.buf[56..64].copy_from_slice(&bit_len.to_be_bytes());
        let block = self.buf;
        self.compress(&block);

        let mut out = [0u8; 32];
        for (i, word) in self.state.iter().enumerate() {
            out[i * 4..i * 4 + 4].copy_from_slice(&word.to_be_bytes());
        }
        out
    }

    pub fn finalize_hex(self) -> String {
        const HEX: &[u8; 16] = b"0123456789abcdef";
        let digest = self.finalize();
        let mut s = String::with_capacity(64);
        for b in digest {
            s.push(HEX[(b >> 4) as usize] as char);
            s.push(HEX[(b & 0x0F) as usize] as char);
        }
        s
    }

    pub fn digest_hex(data: &[u8]) -> String {
        let mut h = Self::new();
        h.update(data);
        h.finalize_hex()
    }

    fn compress(&mut self, block: &[u8; 64]) {
        let mut w = [0u32; 64];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([
                block[i * 4],
                block[i * 4 + 1],
                block[i * 4 + 2],
                block[i * 4 + 3],
            ]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16]
                .wrapping_add(s0)
                .wrapping_add(w[i - 7])
                .wrapping_add(s1);
        }

        let [mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut h] = self.state;
        for (k_i, w_i) in Self::K.iter().zip(w.iter()) {
            let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
            let ch = (e & f) ^ ((!e) & g);
            let temp1 = h
                .wrapping_add(s1)
                .wrapping_add(ch)
                .wrapping_add(*k_i)
                .wrapping_add(*w_i);
            let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
            let maj = (a & b) ^ (a & c) ^ (b & c);
            let temp2 = s0.wrapping_add(maj);

            h = g;
            g = f;
            f = e;
            e = d.wrapping_add(temp1);
            d = c;
            c = b;
            b = a;
            a = temp1.wrapping_add(temp2);
        }

        self.state[0] = self.state[0].wrapping_add(a);
        self.state[1] = self.state[1].wrapping_add(b);
        self.state[2] = self.state[2].wrapping_add(c);
        self.state[3] = self.state[3].wrapping_add(d);
        self.state[4] = self.state[4].wrapping_add(e);
        self.state[5] = self.state[5].wrapping_add(f);
        self.state[6] = self.state[6].wrapping_add(g);
        self.state[7] = self.state[7].wrapping_add(h);
    }
}

/// Computes the lowercase hex SHA-256 digest of a file on disk using bounded streaming reads.
pub fn sha256_file(path: &Path) -> Result<String, UpdateError> {
    let mut file = File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buf = [0u8; 32 * 1024];
    loop {
        let n = file.read(&mut buf)?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(hasher.finalize_hex())
}

/// Validates that `bytes` starts with a valid Windows PE (`MZ` + `PE\0\0`) header targeting x64/x86/ARM64.
pub fn validate_pe_header(bytes: &[u8]) -> Result<(), UpdateError> {
    if bytes.len() < 64 {
        return Err(UpdateError::InvalidPeHeader(
            "file shorter than DOS header".into(),
        ));
    }
    if bytes[0] != b'M' || bytes[1] != b'Z' {
        return Err(UpdateError::InvalidPeHeader("missing MZ signature".into()));
    }
    let e_lfanew = u32::from_le_bytes([bytes[60], bytes[61], bytes[62], bytes[63]]) as usize;
    if e_lfanew < 64 || e_lfanew.checked_add(6).is_none_or(|end| end > bytes.len()) {
        return Err(UpdateError::InvalidPeHeader(
            "PE header offset out of bounds".into(),
        ));
    }
    if &bytes[e_lfanew..e_lfanew + 4] != b"PE\0\0" {
        return Err(UpdateError::InvalidPeHeader(
            "missing PE\\0\\0 signature".into(),
        ));
    }
    let machine = u16::from_le_bytes([bytes[e_lfanew + 4], bytes[e_lfanew + 5]]);
    // Accept x64 (0x8664), x86 (0x014C, Inno Setup stubs), or ARM64 (0xAA64).
    if !matches!(machine, 0x8664 | 0x014C | 0xAA64) {
        return Err(UpdateError::InvalidPeHeader(format!(
            "unexpected PE machine 0x{machine:04X}"
        )));
    }
    Ok(())
}

/// Result of verifying a downloaded update binary.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VerifiedArtifact {
    pub size_bytes: u64,
    pub sha256_hex: String,
    pub checksum_verified: bool,
}

/// Verifies file size bounds, Windows PE header, and (when provided) exact SHA-256 digest.
pub fn verify_downloaded_artifact(
    path: &Path,
    expected_size: Option<u64>,
    expected_sha256: Option<&str>,
) -> Result<VerifiedArtifact, UpdateError> {
    let meta = std::fs::metadata(path)?;
    let size_bytes = meta.len();
    if !(64..=MAX_UPDATE_DOWNLOAD_BYTES).contains(&size_bytes) {
        return Err(UpdateError::InvalidFileSize(format!(
            "{size_bytes} bytes out of allowed range"
        )));
    }
    if let Some(exp) = expected_size
        && exp > 0
        && size_bytes != exp
    {
        return Err(UpdateError::InvalidFileSize(format!(
            "expected {exp} bytes, got {size_bytes}"
        )));
    }

    let mut file = File::open(path)?;
    let mut header_buf = vec![0u8; (size_bytes as usize).min(4096)];
    file.read_exact(&mut header_buf)?;
    validate_pe_header(&header_buf)?;

    let actual_sha256 = sha256_file(path)?;
    let checksum_verified = if let Some(expected) = expected_sha256 {
        let exp_lower = expected.trim().to_ascii_lowercase();
        if actual_sha256 != exp_lower {
            return Err(UpdateError::ChecksumMismatch {
                expected: exp_lower,
                actual: actual_sha256,
            });
        }
        true
    } else {
        false
    };

    Ok(VerifiedArtifact {
        size_bytes,
        sha256_hex: actual_sha256,
        checksum_verified,
    })
}

/// Serializable update state shared across core, providers, settings UI, and island controller.
#[derive(Debug, Clone, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(tag = "status", rename_all = "camelCase")]
pub enum UpdateSnapshot {
    #[default]
    Idle,
    Checking,
    UpToDate {
        checked_at_unix_secs: i64,
    },
    Available {
        version: String,
        release_notes: String,
        release_url: String,
        asset_name: String,
        asset_size: u64,
        install_kind: InstallKind,
        has_checksum: bool,
    },
    Downloading {
        version: String,
        downloaded_bytes: u64,
        total_bytes: u64,
    },
    Verifying {
        version: String,
    },
    ReadyToInstall {
        version: String,
        staged_path: String,
        install_kind: InstallKind,
        checksum_verified: bool,
    },
    Installing {
        version: String,
    },
    Error {
        message: String,
        can_retry: bool,
        version: Option<String>,
        release_url: Option<String>,
    },
}

impl UpdateSnapshot {
    pub fn available_version(&self) -> Option<&str> {
        match self {
            Self::Available { version, .. }
            | Self::Downloading { version, .. }
            | Self::Verifying { version }
            | Self::ReadyToInstall { version, .. }
            | Self::Installing { version } => Some(version.as_str()),
            Self::Error { version, .. } => version.as_deref(),
            Self::Idle | Self::Checking | Self::UpToDate { .. } => None,
        }
    }

    pub fn is_busy(&self) -> bool {
        matches!(
            self,
            Self::Checking
                | Self::Downloading { .. }
                | Self::Verifying { .. }
                | Self::Installing { .. }
        )
    }

    pub fn download_percent(&self) -> Option<u8> {
        match self {
            Self::Downloading {
                downloaded_bytes,
                total_bytes,
                ..
            } if *total_bytes > 0 => {
                let pct = ((*downloaded_bytes).saturating_mul(100) / *total_bytes).min(100);
                Some(pct as u8)
            }
            _ => None,
        }
    }
}

/// Returns `true` when an automatic background update check is due and permitted.
pub fn should_auto_check(
    config: &AppConfig,
    last_check_unix_secs: Option<i64>,
    now_unix_secs: i64,
    is_hidden: bool,
    is_yielding_fullscreen: bool,
    is_busy: bool,
) -> bool {
    if !config.auto_check_updates || is_hidden || is_yielding_fullscreen || is_busy {
        return false;
    }
    match last_check_unix_secs {
        None => true,
        Some(prev) => now_unix_secs.saturating_sub(prev) >= AUTO_UPDATE_CHECK_INTERVAL_SECS,
    }
}

/// Returns `true` when a newly discovered version should surface a Dynamic Island light notice.
pub fn should_notify_island(config: &AppConfig, latest_version: &str, manual: bool) -> bool {
    if manual {
        return true;
    }
    let Some(skipped) = config
        .skipped_version
        .as_deref()
        .and_then(normalize_version_tag)
    else {
        return true;
    };
    let Some(latest) = normalize_version_tag(latest_version) else {
        return false;
    };
    skipped != latest
}

/// Returns `true` when `path` is safe to interpolate into a quoted Windows `cmd.exe` batch script.
pub fn is_safe_cmd_path(path: &Path) -> bool {
    let s = path.to_string_lossy();
    if s.is_empty() || s.len() > 260 {
        return false;
    }
    !s.chars()
        .any(|c| c.is_control() || matches!(c, '"' | '&' | '|' | '<' | '>' | '^' | '%' | '!'))
}

/// Generates a Windows `.cmd` helper script that waits for `pid` to exit, runs the downloaded
/// Inno Setup installer silently, relaunches `current_exe`, and cleans up temporary files.
pub fn build_installer_update_script(
    pid: u32,
    current_exe: &Path,
    setup_exe: &Path,
) -> Result<String, UpdateError> {
    if !is_safe_cmd_path(current_exe) {
        return Err(UpdateError::UnsafePath(current_exe.display().to_string()));
    }
    if !is_safe_cmd_path(setup_exe) {
        return Err(UpdateError::UnsafePath(setup_exe.display().to_string()));
    }
    let cur = current_exe.to_string_lossy();
    let setup = setup_exe.to_string_lossy();
    Ok(format!(
        "@echo off\r\n\
         setlocal\r\n\
         set \"TARGET_PID={pid}\"\r\n\
         set \"CUR_EXE={cur}\"\r\n\
         set \"SETUP_EXE={setup}\"\r\n\
         set /a RETRIES=0\r\n\
         :wait_exit\r\n\
         tasklist /FI \"PID eq %TARGET_PID%\" 2>nul | find /I \"%TARGET_PID%\" >nul\r\n\
         if not errorlevel 1 (\r\n\
           set /a RETRIES+=1\r\n\
           if %RETRIES% GEQ 60 goto run_setup\r\n\
           ping -n 2 127.0.0.1 >nul\r\n\
           goto wait_exit\r\n\
         )\r\n\
         :run_setup\r\n\
         \"%SETUP_EXE%\" /VERYSILENT /NORESTART /CLOSEAPPLICATIONS\r\n\
         if errorlevel 1 goto cleanup\r\n\
         if exist \"%CUR_EXE%\" start \"\" \"%CUR_EXE%\"\r\n\
         :cleanup\r\n\
         del /f /q \"%SETUP_EXE%\" >nul 2>&1\r\n\
         del /f /q \"%~f0\" >nul 2>&1\r\n"
    ))
}

/// Generates a Windows `.cmd` helper script that waits for `pid` to exit and release its file
/// handle, atomically swaps `staged_exe` into `current_exe` with backup & rollback on failure,
/// relaunches `current_exe`, and cleans up temporary artifacts.
pub fn build_portable_update_script(
    pid: u32,
    current_exe: &Path,
    staged_exe: &Path,
    backup_exe: &Path,
) -> Result<String, UpdateError> {
    for p in [current_exe, staged_exe, backup_exe] {
        if !is_safe_cmd_path(p) {
            return Err(UpdateError::UnsafePath(p.display().to_string()));
        }
    }
    let cur = current_exe.to_string_lossy();
    let staged = staged_exe.to_string_lossy();
    let backup = backup_exe.to_string_lossy();
    Ok(format!(
        "@echo off\r\n\
         setlocal\r\n\
         set \"TARGET_PID={pid}\"\r\n\
         set \"CUR_EXE={cur}\"\r\n\
         set \"STAGED_EXE={staged}\"\r\n\
         set \"BACKUP_EXE={backup}\"\r\n\
         set /a RETRIES=0\r\n\
         :wait_exit\r\n\
         tasklist /FI \"PID eq %TARGET_PID%\" 2>nul | find /I \"%TARGET_PID%\" >nul\r\n\
         if not errorlevel 1 (\r\n\
           set /a RETRIES+=1\r\n\
           if %RETRIES% GEQ 60 goto cleanup_fail\r\n\
           ping -n 2 127.0.0.1 >nul\r\n\
           goto wait_exit\r\n\
         )\r\n\
         set /a SWAP_TRIES=0\r\n\
         :swap_retry\r\n\
         if exist \"%BACKUP_EXE%\" del /f /q \"%BACKUP_EXE%\" >nul 2>&1\r\n\
         move /Y \"%CUR_EXE%\" \"%BACKUP_EXE%\" >nul 2>&1\r\n\
         if errorlevel 1 (\r\n\
           set /a SWAP_TRIES+=1\r\n\
           if %SWAP_TRIES% GEQ 15 goto cleanup_fail\r\n\
           ping -n 2 127.0.0.1 >nul\r\n\
           goto swap_retry\r\n\
         )\r\n\
         move /Y \"%STAGED_EXE%\" \"%CUR_EXE%\" >nul 2>&1\r\n\
         if errorlevel 1 (\r\n\
           move /Y \"%BACKUP_EXE%\" \"%CUR_EXE%\" >nul 2>&1\r\n\
           goto cleanup_fail\r\n\
         )\r\n\
         start \"\" \"%CUR_EXE%\"\r\n\
         ping -n 2 127.0.0.1 >nul\r\n\
         del /f /q \"%BACKUP_EXE%\" >nul 2>&1\r\n\
         del /f /q \"%~f0\" >nul 2>&1\r\n\
         exit /b 0\r\n\
         :cleanup_fail\r\n\
         if exist \"%STAGED_EXE%\" del /f /q \"%STAGED_EXE%\" >nul 2>&1\r\n\
         del /f /q \"%~f0\" >nul 2>&1\r\n\
         exit /b 1\r\n"
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;

    fn sample_pe_bytes(machine: u16) -> Vec<u8> {
        let mut buf = vec![0u8; 256];
        buf[0] = b'M';
        buf[1] = b'Z';
        let pe_off: u32 = 0x80;
        buf[60..64].copy_from_slice(&pe_off.to_le_bytes());
        let off = pe_off as usize;
        buf[off..off + 4].copy_from_slice(b"PE\0\0");
        buf[off + 4..off + 6].copy_from_slice(&machine.to_le_bytes());
        buf
    }

    #[test]
    fn semver_parsing_and_ordering() {
        assert!(is_newer_version("0.3.0", "0.3.1"));
        assert!(is_newer_version("0.3.0", "v0.4.0"));
        assert!(is_newer_version("0.3.0-rc.1", "0.3.0"));
        assert!(is_newer_version("0.3.0-alpha.2", "0.3.0-alpha.10"));
        assert!(is_newer_version("0.3.0-alpha.1", "0.3.0-beta.1"));
        assert!(is_newer_version("0.3.0-1", "0.3.0-alpha"));
        assert!(!is_newer_version("0.3.0", "0.3.0"));
        assert!(!is_newer_version("0.3.0", "0.3.0+build.99"));
        assert!(!is_newer_version("0.4.0", "0.3.9"));
        assert!(!is_newer_version("0.3.0", "0.3.0-rc.1"));
        assert!(!is_newer_version("0.3.0", "invalid"));

        assert!(SemVer::parse("1.2.3-rc.1+sha.abc").unwrap().is_prerelease());
        assert!(!SemVer::parse("v1.2.3").unwrap().is_prerelease());

        for bad in [
            "",
            "v",
            "1.2",
            "1.2.3.4",
            "1.2.x",
            "1.2.3-",
            "1.2.3-rc..1",
            "1.2.3+",
            "1.2.3+meta/1",
        ] {
            assert!(SemVer::parse(bad).is_err(), "expected {bad:?} to fail");
        }
    }

    #[test]
    fn url_and_redirect_allowlist_enforces_official_github_https() {
        assert!(validate_release_api_url(GITHUB_LATEST_RELEASE_API_URL).is_ok());
        assert!(
            validate_release_api_url(
                "https://api.github.com:443/repos/Lightofwang/Dland/releases/latest"
            )
            .is_ok()
        );
        assert!(
            validate_release_api_url(
                "http://api.github.com/repos/Lightofwang/Dland/releases/latest"
            )
            .is_err()
        );
        assert!(
            validate_release_api_url("https://api.github.com/repos/evil/Dland/releases/latest")
                .is_err()
        );
        assert!(
            validate_release_api_url("https://evil.com/repos/Lightofwang/Dland/releases/latest")
                .is_err()
        );

        assert!(
            validate_release_page_url("https://github.com/Lightofwang/Dland/releases/tag/v0.4.0")
                .is_ok()
        );
        assert!(
            validate_release_page_url("https://github.com/other/Dland/releases/tag/v0.4.0")
                .is_err()
        );

        let allowed_downloads = [
            "https://github.com/Lightofwang/Dland/releases/download/v0.4.0/DLAND-0.4.0-win-x64.exe",
            "https://objects.githubusercontent.com/github-production-release-asset-2e65be/123/asset?X-Amz-Signature=abc",
            "https://release-assets.githubusercontent.com/github-production-release-asset/123",
            "https://github-releases.githubusercontent.com/123/file.exe",
        ];
        for url in allowed_downloads {
            assert!(validate_download_url(url).is_ok(), "should allow {url}");
            assert!(
                validate_redirect_url(url).is_ok(),
                "should allow redirect {url}"
            );
        }

        let rejected_downloads = [
            "http://github.com/Lightofwang/Dland/releases/download/v0.4.0/DLAND.exe",
            "https://github.com/OtherUser/Dland/releases/download/v0.4.0/DLAND.exe",
            "https://github.com/Lightofwang/Dland/raw/main/DLAND.exe",
            "https://evil.example.com/DLAND.exe",
            "https://objects.githubusercontent.com.evil.com/DLAND.exe",
            "https://user@objects.githubusercontent.com/DLAND.exe",
            "https://objects.githubusercontent.com:8443/DLAND.exe",
            "https://objects.githubusercontent.com/DLAND.exe#frag",
            "https://objects.githubusercontent.com/DLAND.exe\r\nX-Inject: 1",
        ];
        for url in rejected_downloads {
            assert!(validate_download_url(url).is_err(), "should reject {url}");
            assert!(
                validate_redirect_url(url).is_err(),
                "should reject redirect {url}"
            );
        }
    }

    #[test]
    fn github_release_json_parsing_and_asset_selection() {
        let json = r###"{
            "tag_name": "v0.4.0",
            "name": "DLAND v0.4.0",
            "draft": false,
            "prerelease": false,
            "html_url": "https://github.com/Lightofwang/Dland/releases/tag/v0.4.0",
            "body": "## What's Changed\n- **Auto Update**: In-app updater\n- `WinHTTP` streaming\n**Full Changelog**: https://github.com/Lightofwang/Dland/compare/v0.3.0...v0.4.0",
            "assets": [
                {
                    "name": "DLAND-0.4.0-win-x64.exe",
                    "browser_download_url": "https://github.com/Lightofwang/Dland/releases/download/v0.4.0/DLAND-0.4.0-win-x64.exe",
                    "size": 1500000
                },
                {
                    "name": "DLAND-0.4.0-win-x64-setup.exe",
                    "browser_download_url": "https://github.com/Lightofwang/Dland/releases/download/v0.4.0/DLAND-0.4.0-win-x64-setup.exe",
                    "size": 1800000
                },
                {
                    "name": "SHA256SUMS.txt",
                    "browser_download_url": "https://github.com/Lightofwang/Dland/releases/download/v0.4.0/SHA256SUMS.txt",
                    "size": 300
                },
                {
                    "name": "evil.exe",
                    "browser_download_url": "https://evil.com/evil.exe",
                    "size": 100
                }
            ]
        }"###;

        let rel = parse_github_release_json(json).unwrap();
        assert_eq!(rel.version, "0.4.0");
        assert_eq!(rel.assets.len(), 3); // untrusted evil.exe filtered out
        assert!(rel.notes_summary.contains("Auto Update"));
        assert!(!rel.notes_summary.contains("Full Changelog"));

        let inst = select_release_assets(&rel, InstallKind::Installer).unwrap();
        assert_eq!(inst.binary.name, "DLAND-0.4.0-win-x64-setup.exe");
        assert_eq!(inst.effective_install_kind, InstallKind::Installer);
        assert!(inst.checksums.is_some());

        let port = select_release_assets(&rel, InstallKind::Portable).unwrap();
        assert_eq!(port.binary.name, "DLAND-0.4.0-win-x64.exe");
        assert_eq!(port.effective_install_kind, InstallKind::Portable);
        assert!(port.checksums.is_some());

        // Draft releases are rejected.
        let draft_err = parse_github_release_json(r#"{"tag_name":"v0.5.0","draft":true}"#);
        assert_eq!(draft_err.unwrap_err(), UpdateError::DraftRelease);
    }

    #[test]
    fn install_kind_detection_and_fallback_selection() {
        let exe = Path::new(r"C:\Users\Alice\AppData\Local\Programs\DLAND\DLAND.exe");
        let reg_dir = Path::new(r"C:\Users\Alice\AppData\Local\Programs\DLAND\");
        assert_eq!(
            detect_install_kind(exe, Some(reg_dir), false),
            InstallKind::Installer
        );
        assert_eq!(detect_install_kind(exe, None, true), InstallKind::Installer);
        assert_eq!(detect_install_kind(exe, None, false), InstallKind::Portable);

        // Fallback when only standalone asset exists.
        let rel = ReleaseInfo {
            tag_name: "v0.4.0".into(),
            version: "0.4.0".into(),
            title: "v0.4.0".into(),
            notes_summary: String::new(),
            html_url: GITHUB_RELEASES_PAGE_URL.into(),
            prerelease: false,
            assets: vec![ReleaseAsset {
                name: "DLAND-0.4.0-win-x64.exe".into(),
                download_url: "https://github.com/Lightofwang/Dland/releases/download/v0.4.0/DLAND-0.4.0-win-x64.exe".into(),
                size: 1_200_000,
            }],
        };
        let sel = select_release_assets(&rel, InstallKind::Installer).unwrap();
        assert_eq!(sel.effective_install_kind, InstallKind::Portable);
        assert!(sel.checksums.is_none());
    }

    #[test]
    fn sha256_known_vectors_and_sums_parser() {
        // FIPS 180-4 official test vectors
        assert_eq!(
            Sha256::digest_hex(b""),
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"
        );
        assert_eq!(
            Sha256::digest_hex(b"abc"),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
        assert_eq!(
            Sha256::digest_hex(b"abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq"),
            "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"
        );

        let sums = "\
ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad  DLAND-0.4.0-win-x64.exe\r\n\
248D6A61D20638B8E5C026930C3E6039A33CE45964FF2167F6ECEDD419DB06C1 *DLAND-0.4.0-win-x64-setup.exe\n";
        assert_eq!(
            parse_sha256sums(sums, "DLAND-0.4.0-win-x64.exe").as_deref(),
            Some("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")
        );
        assert_eq!(
            parse_sha256sums(sums, "DLAND-0.4.0-win-x64-setup.exe").as_deref(),
            Some("248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1")
        );
        assert!(parse_sha256sums(sums, "missing.exe").is_none());
    }

    #[test]
    fn pe_validation_and_artifact_verification() {
        let pe = sample_pe_bytes(0x8664);
        assert!(validate_pe_header(&pe).is_ok());
        assert!(validate_pe_header(&sample_pe_bytes(0x014C)).is_ok());
        assert!(validate_pe_header(&sample_pe_bytes(0xDEAD)).is_err());
        assert!(validate_pe_header(b"not a pe").is_err());

        let tmp =
            std::env::temp_dir().join(format!("dland_updater_test_{}.exe", std::process::id()));
        std::fs::write(&tmp, &pe).unwrap();
        let expected_hash = Sha256::digest_hex(&pe);

        let verified =
            verify_downloaded_artifact(&tmp, Some(pe.len() as u64), Some(&expected_hash)).unwrap();
        assert!(verified.checksum_verified);
        assert_eq!(verified.size_bytes, pe.len() as u64);

        let no_sum = verify_downloaded_artifact(&tmp, Some(pe.len() as u64), None).unwrap();
        assert!(!no_sum.checksum_verified);

        let bad_hash = verify_downloaded_artifact(&tmp, None, Some(&"0".repeat(64)));
        assert!(matches!(
            bad_hash,
            Err(UpdateError::ChecksumMismatch { .. })
        ));

        let bad_size = verify_downloaded_artifact(&tmp, Some(9999), None);
        assert!(matches!(bad_size, Err(UpdateError::InvalidFileSize(_))));

        let _ = std::fs::remove_file(&tmp);
    }

    #[test]
    fn auto_check_scheduling_and_island_notification_rules() {
        let mut cfg = AppConfig::default();
        assert!(should_auto_check(&cfg, None, 10_000, false, false, false));
        assert!(!should_auto_check(&cfg, None, 10_000, true, false, false));
        assert!(!should_auto_check(&cfg, None, 10_000, false, true, false));
        assert!(!should_auto_check(&cfg, None, 10_000, false, false, true));
        assert!(!should_auto_check(
            &cfg,
            Some(10_000),
            10_000 + AUTO_UPDATE_CHECK_INTERVAL_SECS - 1,
            false,
            false,
            false
        ));
        assert!(should_auto_check(
            &cfg,
            Some(10_000),
            10_000 + AUTO_UPDATE_CHECK_INTERVAL_SECS,
            false,
            false,
            false
        ));
        cfg.auto_check_updates = false;
        assert!(!should_auto_check(&cfg, None, 10_000, false, false, false));

        cfg.skipped_version = Some("v0.4.0".into());
        assert!(!should_notify_island(&cfg, "0.4.0", false));
        assert!(should_notify_island(&cfg, "0.4.0", true));
        assert!(should_notify_island(&cfg, "0.4.1", false));
    }

    #[test]
    fn update_snapshot_helpers_and_script_generation() {
        let dl = UpdateSnapshot::Downloading {
            version: "0.4.0".into(),
            downloaded_bytes: 500,
            total_bytes: 1000,
        };
        assert_eq!(dl.download_percent(), Some(50));
        assert!(dl.is_busy());
        assert_eq!(dl.available_version(), Some("0.4.0"));

        let cur = PathBuf::from(r"C:\Apps\DLAND\DLAND.exe");
        let setup = PathBuf::from(r"C:\Temp\DLAND-0.4.0-win-x64-setup.exe");
        let staged = PathBuf::from(r"C:\Temp\DLAND-0.4.0-win-x64.exe");
        let backup = PathBuf::from(r"C:\Apps\DLAND\DLAND.exe.old");

        let inst_script = build_installer_update_script(4242, &cur, &setup).unwrap();
        assert!(inst_script.contains("TARGET_PID=4242"));
        assert!(inst_script.contains("/VERYSILENT /NORESTART"));

        let port_script = build_portable_update_script(4242, &cur, &staged, &backup).unwrap();
        assert!(port_script.contains("TARGET_PID=4242"));
        assert!(port_script.contains("move /Y \"%STAGED_EXE%\" \"%CUR_EXE%\""));
        assert!(port_script.contains("move /Y \"%BACKUP_EXE%\" \"%CUR_EXE%\""));

        // Reject shell metacharacters
        let evil = PathBuf::from(r"C:\Temp\DLAND & calc.exe");
        assert!(build_installer_update_script(1, &cur, &evil).is_err());
        assert!(build_portable_update_script(1, &cur, &evil, &backup).is_err());
    }
}
