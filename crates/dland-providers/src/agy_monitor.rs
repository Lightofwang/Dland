//! Antigravity (AGY) local read-only quota & context-window monitor (retained per user choice).
//!
//! Full SQLite/protobuf read-only reader port is scheduled for M5 using models in `dland_core::agy`.

use dland_core::agy::AgyAccountQuota;

#[derive(Debug, Default)]
pub struct AgyMonitorState {
    pub accounts: Vec<AgyAccountQuota>,
}
