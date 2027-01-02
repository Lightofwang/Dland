//! Pure cross-platform domain logic for **DLAND**.
//!
//! This crate has zero Win32/GUI dependencies so every core invariant—physics
//! springs, G3 squircle geometry & hit-testing, activity arbitration, config
//! migration, vector screenshot annotations with undo/redo, privacy redaction,
//! multi-source lyrics parsing, weather outlook logic, and AGY quota models—can
//! be unit-tested on both Linux and Windows.

pub mod activity;
pub mod agy;
pub mod annotation;
pub mod centering;
pub mod config;
pub mod contrast;
pub mod fly_in;
pub mod hotkey;
pub mod i18n;
pub mod island_state;
pub mod lyrics;
pub mod privacy_redact;
pub mod rolling_clock;
pub mod scheduler;
pub mod spring;
pub mod squircle;
pub mod storage_pager;
pub mod toolbar;
pub mod updater;
pub mod version;
pub mod weather;
