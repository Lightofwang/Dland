//! Build script for `DLAND.exe`.
//!
//! Only embeds the Windows icon/manifest resource when running on a Windows host
//! targeting Windows, so `cargo check --target x86_64-pc-windows-msvc` succeeds
//! cleanly from Linux CI or dev containers without requiring `rc.exe`.

fn main() {
    let target_os = std::env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();
    let host_os = std::env::consts::OS;
    println!("cargo:rerun-if-changed=../../assets/app.ico");
    println!("cargo:rerun-if-changed=../../assets/app.manifest");

    if target_os == "windows" && host_os == "windows" {
        // M1 will hook native rc.exe embedding via `winresource` or custom `.rc` invocation.
        println!("cargo:rustc-link-arg=/MANIFEST:EMBED");
        println!("cargo:rustc-link-arg=/MANIFESTINPUT:../../assets/app.manifest");
    }
}
