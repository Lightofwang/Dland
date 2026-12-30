//! Pure `std` release version parsing, validation, and Windows PE version packing.
//!
//! Kept dependency-free so `crates/dland-core/build.rs`, `crates/dland-app/build.rs`,
//! and `dland_core::version` all share a single authoritative implementation.

/// Compile-time environment variable used by release builds to inject the tag version
/// (e.g. `DLAND_RELEASE_VERSION=0.3.0` or `DLAND_RELEASE_VERSION=v0.3.0-rc.1`).
pub const RELEASE_VERSION_ENV: &str = "DLAND_RELEASE_VERSION";

/// Parses and validates a SemVer-compatible release version string.
///
/// - Trims surrounding ASCII/Unicode whitespace.
/// - Strips at most one leading `'v'` or `'V'` tag prefix.
/// - Requires `MAJOR.MINOR.PATCH` where each component is a non-empty ASCII `u16`.
/// - Optionally accepts `-prerelease` and/or `+build` dot-separated `[0-9A-Za-z-]+` identifiers.
pub fn normalize_and_validate_version(raw: &str) -> Result<String, String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err("version string must not be empty".to_string());
    }

    let stripped = trimmed
        .strip_prefix('v')
        .or_else(|| trimmed.strip_prefix('V'))
        .unwrap_or(trimmed);

    let (without_build, build) = match stripped.split_once('+') {
        Some((before, after)) => (before, Some(after)),
        None => (stripped, None),
    };

    let (core, prerelease) = match without_build.split_once('-') {
        Some((before, after)) => (before, Some(after)),
        None => (without_build, None),
    };

    let _ = parse_core_triple(core)?;

    if let Some(pre) = prerelease {
        validate_dot_identifiers(pre, "prerelease")?;
    }

    if let Some(meta) = build {
        validate_dot_identifiers(meta, "build metadata")?;
    }

    Ok(stripped.to_string())
}

/// Resolves the effective application version from an optional release override
/// (typically `DLAND_RELEASE_VERSION`) and a fallback package version (`CARGO_PKG_VERSION`).
///
/// When `release_override` is `None` or whitespace-only, falls back to `pkg_version`.
pub fn resolve_app_version(
    release_override: Option<&str>,
    pkg_version: &str,
) -> Result<String, String> {
    match release_override {
        Some(raw) if !raw.trim().is_empty() => normalize_and_validate_version(raw),
        _ => normalize_and_validate_version(pkg_version),
    }
}

/// Extracts `(major, minor, patch)` from a valid version string and packs them into
/// the 64-bit `VS_FIXEDFILEINFO` layout expected by `winresource::VersionInfo`:
/// `(major << 48) | (minor << 32) | (patch << 16)`.
pub fn parse_windows_version_u64(version: &str) -> Option<u64> {
    let normalized = normalize_and_validate_version(version).ok()?;
    let core = normalized.split(['-', '+']).next()?;
    let (major, minor, patch) = parse_core_triple(core).ok()?;
    Some((u64::from(major) << 48) | (u64::from(minor) << 32) | (u64::from(patch) << 16))
}

/// Formats a version label for UI display as `vX.Y.Z` without duplicating a leading `v`/`V`.
pub fn format_display_version(version: &str) -> String {
    let trimmed = version.trim();
    let clean = trimmed
        .strip_prefix('v')
        .or_else(|| trimmed.strip_prefix('V'))
        .unwrap_or(trimmed);
    format!("v{clean}")
}

fn parse_core_triple(core: &str) -> Result<(u16, u16, u16), String> {
    let mut parts = core.split('.');
    let major = parse_u16_component(parts.next(), "major")?;
    let minor = parse_u16_component(parts.next(), "minor")?;
    let patch = parse_u16_component(parts.next(), "patch")?;
    if parts.next().is_some() {
        return Err(format!(
            "expected MAJOR.MINOR.PATCH, found extra components in '{core}'"
        ));
    }
    Ok((major, minor, patch))
}

fn parse_u16_component(part: Option<&str>, name: &str) -> Result<u16, String> {
    let s = part.ok_or_else(|| format!("missing {name} version component"))?;
    if s.is_empty() || !s.bytes().all(|b| b.is_ascii_digit()) {
        return Err(format!("invalid {name} version component '{s}'"));
    }
    s.parse::<u16>()
        .map_err(|_| format!("{name} version component '{s}' overflows u16"))
}

fn validate_dot_identifiers(segment: &str, label: &str) -> Result<(), String> {
    if segment.is_empty() {
        return Err(format!("{label} segment must not be empty"));
    }
    for ident in segment.split('.') {
        if ident.is_empty()
            || !ident
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'-')
        {
            return Err(format!("invalid {label} identifier '{ident}'"));
        }
    }
    Ok(())
}
