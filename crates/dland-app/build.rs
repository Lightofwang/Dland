//! Build script for `DLAND.exe`.
//!
//! Only embeds the Windows manifest when running on a Windows host targeting Windows,
//! so `cargo check --target x86_64-pc-windows-msvc` succeeds cleanly on Linux.

use std::path::Path;

fn main() {
    let target_os = std::env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();
    let host_os = std::env::consts::OS;
    let manifest_dir = std::env::var("CARGO_MANIFEST_DIR").unwrap_or_else(|_| ".".into());
    let manifest_path = Path::new(&manifest_dir).join("../../assets/app.manifest");

    println!("cargo:rerun-if-changed=../../assets/app.ico");
    println!("cargo:rerun-if-changed=../../assets/app.manifest");

    if target_os == "windows"
        && host_os == "windows"
        && let Ok(abs) = manifest_path.canonicalize()
    {
        println!("cargo:rustc-link-arg=/MANIFEST:EMBED");
        println!("cargo:rustc-link-arg=/MANIFESTINPUT:{}", abs.display());
    }
}
