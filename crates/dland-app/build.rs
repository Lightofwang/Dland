//! Build script for `DLAND.exe`.
//!
//! Embeds `assets/app.ico` (resource ID 1), version metadata, and `assets/app.manifest`
//! (`PerMonitorV2`) exclusively into the `DLAND` binary when building on a Windows host
//! targeting Windows, keeping Linux `cargo check --target x86_64-pc-windows-msvc` clean.

use std::path::Path;

fn main() {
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
            .set("InternalName", "DLAND");
        res.compile_for("DLAND")
            .expect("failed to compile Windows resources");
    }
}

fn clean_windows_path(path: &Path) -> String {
    let s = path.to_string_lossy();
    s.strip_prefix(r"\\?\").unwrap_or(&s).to_string()
}
