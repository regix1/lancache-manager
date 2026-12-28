// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

use chrono::NaiveDateTime;

#[derive(Debug, Clone)]
#[allow(dead_code)] // Some fields only used by lancache_processor binary, not by other binaries
pub struct LogEntry {
    pub timestamp: NaiveDateTime,
    pub client_ip: String,
    /// Request method captured from the access-log request line. Corruption detection only
    /// accepts literal GET requests, but other consumers still receive the original value.
    pub method: String,
    pub service: String,
    /// URL exactly as captured from the request line. `url` below retains the parser's historic
    /// slash-normalized form for existing consumers, while corruption evidence exposes this raw
    /// value and derives nginx identity through `cache_utils::nginx_cache_uri`.
    pub(crate) raw_url: String,
    pub url: String,
    pub status_code: i32,
    pub bytes_served: i64,
    pub cache_status: String,
    pub depot_id: Option<u32>,
    /// Blizzard TACT product code parsed from the CDN path (e.g. "wow", "fenris").
    /// Only populated for the `blizzard` service; None otherwise. Used to map a
    /// Blizzard download to a game name and to group sessions per game.
    pub tact_product: Option<String>,
    /// HTTP Range header value (e.g., "bytes=0-1048575"). Empty if not present.
    /// Used to distinguish WSUS/BITS range requests from corruption retries.
    pub http_range: String,
    /// Riot CDN host parsed from the access.log `$host` field (e.g. "lol.dyn.riotcdn.net").
    /// Only populated (lowercased) for the `riot` service; None otherwise. Riot bundle
    /// URLs carry no product slug, so the host is the only per-game discriminator — used
    /// to map a Riot download to a game name and to group/dedup sessions per game.
    pub cdn_host: Option<String>,
}

/// A heartbeat line carrying a prefill run token: the address the cache logged for that run's
/// start request. Stored as the run's prefill address, never as a log entry.
#[derive(Debug)]
pub struct PrefillProbeHit {
    pub token: uuid::Uuid,
    pub client_ip: String,
}

/// Character limits for bounded string columns on "LogEntries". Every value is clamped
/// to its varchar width before insert so one oversized value from any service cannot
/// abort the whole batch transaction. A value from a log line is clamped the same way before
/// it is compared with a stored one, or the two never match.
pub const LOG_ENTRY_CLIENT_IP_MAX_CHARS: usize = 50;
pub const LOG_ENTRY_SERVICE_MAX_CHARS: usize = 50;
pub const LOG_ENTRY_VARCHAR_MAX_CHARS: usize = 16;
pub const LOG_ENTRY_HTTP_RANGE_MAX_CHARS: usize = 2000;
pub const LOG_ENTRY_URL_MAX_CHARS: usize = 2000;
pub const LOG_ENTRY_DATASOURCE_MAX_CHARS: usize = 100;

/// Clamp a value to a column's character limit without splitting a char boundary.
pub fn clamp_chars(value: &str, max_chars: usize) -> &str {
    match value.char_indices().nth(max_chars) {
        Some((byte_index, _)) => &value[..byte_index],
        None => value,
    }
}
