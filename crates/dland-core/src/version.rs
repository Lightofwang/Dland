//! Canonical application version source for **DLAND**.
//!
//! All binaries, UI surfaces (WebView2 & Native Direct2D Settings), and diagnostics
//! should read [`APP_VERSION`] instead of hardcoding version literals or reading
//! `CARGO_PKG_VERSION` directly.
//!
//! At build time, `crates/dland-core/build.rs` resolves [`APP_VERSION`] from the
//! optional [`RELEASE_VERSION_ENV`] (`DLAND_RELEASE_VERSION`) environment variable
//! and falls back to `CARGO_PKG_VERSION` when unset or blank.

#[path = "version_resolve.rs"]
mod resolve;

pub use resolve::{
    RELEASE_VERSION_ENV, format_display_version, normalize_and_validate_version,
    parse_windows_version_u64, resolve_app_version,
};

/// Canonical DLAND application version resolved at compile time.
pub const APP_VERSION: &str = env!("DLAND_APP_VERSION");

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolve_falls_back_to_pkg_version_when_override_missing_or_blank() {
        assert_eq!(resolve_app_version(None, "0.3.0").unwrap(), "0.3.0");
        assert_eq!(resolve_app_version(Some(""), "0.3.0").unwrap(), "0.3.0");
        assert_eq!(
            resolve_app_version(Some("   \t\n "), "0.3.0").unwrap(),
            "0.3.0"
        );
    }

    #[test]
    fn resolve_strips_single_v_prefix_and_preserves_prerelease_and_build() {
        assert_eq!(
            resolve_app_version(Some("v0.3.0"), "0.2.0").unwrap(),
            "0.3.0"
        );
        assert_eq!(
            resolve_app_version(Some("V1.2.3-rc.1"), "0.2.0").unwrap(),
            "1.2.3-rc.1"
        );
        assert_eq!(
            resolve_app_version(Some("  v0.4.0-beta.2+20260401  "), "0.3.0").unwrap(),
            "0.4.0-beta.2+20260401"
        );
        assert_eq!(
            resolve_app_version(Some("0.3.0+build.42"), "0.2.0").unwrap(),
            "0.3.0+build.42"
        );
    }

    #[test]
    fn resolve_rejects_malformed_versions() {
        for bad in [
            "",
            "   ",
            "v",
            "vv0.3.0",
            "0.3",
            "0.3.0.1",
            "0.3.x",
            "65536.0.0",
            "0.3.0-",
            "0.3.0-rc..1",
            "0.3.0-rc_1",
            "0.3.0+",
            "0.3.0+meta..1",
            "0.3.0+meta/1",
            "not-a-version",
        ] {
            assert!(
                normalize_and_validate_version(bad).is_err(),
                "expected '{bad}' to be rejected"
            );
        }
    }

    #[test]
    fn parse_windows_version_u64_packs_major_minor_patch_and_ignores_prerelease() {
        assert_eq!(parse_windows_version_u64("0.3.0"), Some(3u64 << 32));
        assert_eq!(
            parse_windows_version_u64("v1.23.456-rc.2+sha.abc"),
            Some((1u64 << 48) | (23u64 << 32) | (456u64 << 16))
        );
        assert_eq!(parse_windows_version_u64("invalid"), None);
    }

    #[test]
    fn format_display_version_avoids_duplicate_v_prefix() {
        assert_eq!(format_display_version("0.3.0"), "v0.3.0");
        assert_eq!(format_display_version("v0.3.0"), "v0.3.0");
        assert_eq!(format_display_version("V0.3.0-rc.1"), "v0.3.0-rc.1");
        assert_eq!(format_display_version("  0.3.0  "), "v0.3.0");
    }

    #[test]
    fn compiled_app_version_matches_env_or_cargo_pkg_version() {
        let expected = resolve_app_version(
            option_env!("DLAND_RELEASE_VERSION"),
            env!("CARGO_PKG_VERSION"),
        )
        .expect("compiled version should always be valid");
        assert_eq!(APP_VERSION, expected);
        assert!(parse_windows_version_u64(APP_VERSION).is_some());
    }
}
