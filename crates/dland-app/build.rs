//! Build script for `DLAND.exe`.
//!
//! Embeds `assets/app.ico` (resource ID 1), version metadata (honoring
//! `DLAND_RELEASE_VERSION` with fallback to `CARGO_PKG_VERSION`), and
//! `assets/app.manifest` (`PerMonitorV2`) exclusively into the `DLAND` binary
//! when building on a Windows host targeting Windows, keeping Linux
//! `cargo check --target x86_64-pc-windows-msvc` clean.

use std::path::Path;

#[allow(dead_code)]
#[path = "../dland-core/src/version_resolve.rs"]
mod version_resolve;

fn main() {
    println!(
        "cargo:rerun-if-env-changed={}",
        version_resolve::RELEASE_VERSION_ENV
    );

    let pkg_version =
        std::env::var("CARGO_PKG_VERSION").expect("CARGO_PKG_VERSION must be set by Cargo");
    let release_override = std::env::var(version_resolve::RELEASE_VERSION_ENV).ok();
    let app_version =
        version_resolve::resolve_app_version(release_override.as_deref(), &pkg_version)
            .unwrap_or_else(|err| {
                panic!(
                    "Invalid {} value {:?}: {}",
                    version_resolve::RELEASE_VERSION_ENV,
                    release_override.as_deref().unwrap_or(""),
                    err
                );
            });

    let target_os = std::env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();
    let manifest_dir = std::env::var("CARGO_MANIFEST_DIR").unwrap_or_else(|_| ".".into());
    let workspace_root = Path::new(&manifest_dir)
        .parent()
        .and_then(Path::parent)
        .unwrap_or_else(|| Path::new(&manifest_dir));
    let icon_path = workspace_root.join("assets").join("app.ico");
    let manifest_path = workspace_root.join("assets").join("app.manifest");

    println!("cargo:rerun-if-changed={}", icon_path.display());
    println!("cargo:rerun-if-changed={}", manifest_path.display());

    if target_os == "windows" && cfg!(windows) {
        let icon_str = clean_windows_path(&icon_path);
        let manifest_str = clean_windows_path(&manifest_path);
        let mut res = winresource::WindowsResource::new();
        res.set_icon_with_id(&icon_str, "1")
            .set_manifest_file(&manifest_str)
            .set("ProductName", "DLAND")
            .set("FileDescription", "DLAND Dynamic Island & Screenshot")
            .set("OriginalFilename", "DLAND.exe")
            .set("InternalName", "DLAND")
            .set("FileVersion", &app_version)
            .set("ProductVersion", &app_version);
        if let Some(packed_ver) = version_resolve::parse_windows_version_u64(&app_version) {
            res.set_version_info(winresource::VersionInfo::FILEVERSION, packed_ver)
                .set_version_info(winresource::VersionInfo::PRODUCTVERSION, packed_ver);
        }
        res.compile_for("DLAND")
            .expect("failed to compile Windows resources");
    }
}

fn clean_windows_path(path: &Path) -> String {
    let s = path.to_string_lossy();
    s.strip_prefix(r"\\?\").unwrap_or(&s).to_string()
}
