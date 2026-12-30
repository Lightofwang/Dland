//! Build script for `dland-core`.
//!
//! Resolves the canonical `DLAND_APP_VERSION` compile-time constant from the optional
//! `DLAND_RELEASE_VERSION` environment variable (injected by release CI from Git tags),
//! gracefully falling back to `CARGO_PKG_VERSION` for local development and PR builds.

#[allow(dead_code)]
#[path = "src/version_resolve.rs"]
mod version_resolve;

fn main() {
    println!(
        "cargo:rerun-if-env-changed={}",
        version_resolve::RELEASE_VERSION_ENV
    );

    let pkg_version =
        std::env::var("CARGO_PKG_VERSION").expect("CARGO_PKG_VERSION must be set by Cargo");
    let release_override = std::env::var(version_resolve::RELEASE_VERSION_ENV).ok();

    let resolved = version_resolve::resolve_app_version(release_override.as_deref(), &pkg_version)
        .unwrap_or_else(|err| {
            panic!(
                "Invalid {} value {:?}: {}",
                version_resolve::RELEASE_VERSION_ENV,
                release_override.as_deref().unwrap_or(""),
                err
            );
        });

    println!("cargo:rustc-env=DLAND_APP_VERSION={resolved}");
}
