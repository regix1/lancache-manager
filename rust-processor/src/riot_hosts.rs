// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Riot CDN host -> game-name resolution.
//!
//! Riot bundle URLs carry NO product slug
//! (`http://<host>/channels/public/bundles/<HASH>.bundle`), so the only signal
//! that distinguishes League of Legends / Valorant / Legends of Runeterra /
//! Teamfight Tactics is the CDN subdomain host (the access.log `$host`, the 4th
//! quoted field). This is the Riot analog of the Blizzard TACT-product
//! discriminator in `tact_products.rs`.
//!
//! There are four static host->game mappings (hard constants of Riot's network),
//! so this is an inline match rather than a json catalog + loader. Each carries
//! the patchline slug the Riot prefill daemon keys its products by, and the
//! prefill cache match compares those keys.

use std::collections::HashSet;

/// A Riot game: the daemon's patchline slug (its key) and the display name.
#[derive(Debug, PartialEq, Eq)]
pub struct RiotGame {
    pub patchline: &'static str,
    pub name: &'static str,
}

/// Resolve a Riot CDN host (e.g. `lol.dyn.riotcdn.net`) to its game.
///
/// Matches case-insensitively on the subdomain prefix so regional prefixes and
/// the `.dyn.riotcdn.net` suffix are tolerated. Returns `None` for an unknown or
/// absent host (caller falls back to the generic "Riot Games" service label).
pub fn resolve_riot_host(host: &str) -> Option<RiotGame> {
    let h = host.to_lowercase();
    if h.starts_with("lol.") {
        return Some(RiotGame {
            patchline: "league_of_legends",
            name: "League of Legends",
        });
    }
    if h.starts_with("valorant.") {
        return Some(RiotGame {
            patchline: "valorant",
            name: "Valorant",
        });
    }
    if h.starts_with("bacon.") {
        return Some(RiotGame {
            patchline: "bacon",
            name: "Legends of Runeterra",
        });
    }
    if h.starts_with("teamfighttactics.") {
        return Some(RiotGame {
            patchline: "teamfighttactics",
            name: "Teamfight Tactics",
        });
    }
    None
}

/// Per-process telemetry for actual Riot host observations. Counts are unique by normalized host so
/// repeated bundle requests do not fabricate mapping work.
#[derive(Default)]
#[allow(dead_code)]
pub struct RiotMappingCounters {
    processed_hosts: HashSet<String>,
    mapped_hosts: HashSet<String>,
}

#[allow(dead_code)]
pub struct RiotHostObservation {
    pub game_name: Option<&'static str>,
    /// The daemon's patchline slug for the same game; None when `game_name` is None.
    pub patchline: Option<&'static str>,
    pub first_observation: bool,
}

#[allow(dead_code)]
impl RiotMappingCounters {
    pub fn observe(&mut self, host: &str) -> RiotHostObservation {
        let normalized = host.trim().to_lowercase();
        if normalized.is_empty() || normalized == "-" {
            return RiotHostObservation {
                game_name: None,
                patchline: None,
                first_observation: false,
            };
        }

        let (game_name, patchline) = match resolve_riot_host(&normalized) {
            Some(game) => (Some(game.name), Some(game.patchline)),
            None => (None, None),
        };
        let first_observation = self.processed_hosts.insert(normalized.clone());
        if first_observation && game_name.is_some() {
            self.mapped_hosts.insert(normalized);
        }

        RiotHostObservation {
            game_name,
            patchline,
            first_observation,
        }
    }

    pub fn processed(&self) -> u64 {
        self.processed_hosts.len() as u64
    }

    pub fn mapped(&self) -> u64 {
        self.mapped_hosts.len() as u64
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn game(patchline: &'static str, name: &'static str) -> Option<RiotGame> {
        Some(RiotGame { patchline, name })
    }

    #[test]
    fn resolves_known_hosts() {
        assert_eq!(
            resolve_riot_host("lol.dyn.riotcdn.net"),
            game("league_of_legends", "League of Legends")
        );
        assert_eq!(
            resolve_riot_host("valorant.dyn.riotcdn.net"),
            game("valorant", "Valorant")
        );
        assert_eq!(
            resolve_riot_host("bacon.dyn.riotcdn.net"),
            game("bacon", "Legends of Runeterra")
        );
        assert_eq!(
            resolve_riot_host("teamfighttactics.dyn.riotcdn.net"),
            game("teamfighttactics", "Teamfight Tactics")
        );
        assert_eq!(
            resolve_riot_host("teamfighttactics.secure.dyn.riotcdn.net"),
            game("teamfighttactics", "Teamfight Tactics")
        );
    }

    #[test]
    fn is_case_insensitive() {
        assert_eq!(
            resolve_riot_host("LOL.DYN.RIOTCDN.NET"),
            game("league_of_legends", "League of Legends")
        );
        assert_eq!(
            resolve_riot_host("Valorant.Dyn.Riotcdn.Net"),
            game("valorant", "Valorant")
        );
    }

    #[test]
    fn returns_none_for_unknown_or_absent_host() {
        assert_eq!(resolve_riot_host("unknown.dyn.riotcdn.net"), None);
        assert_eq!(resolve_riot_host(""), None);
        assert_eq!(resolve_riot_host("-"), None);
    }

    #[test]
    fn counters_track_unique_known_and_unknown_hosts() {
        let mut counters = RiotMappingCounters::default();

        let known = counters.observe("LOL.DYN.RIOTCDN.NET");
        assert_eq!(known.game_name, Some("League of Legends"));
        assert_eq!(known.patchline, Some("league_of_legends"));
        assert!(known.first_observation);

        let duplicate = counters.observe("lol.dyn.riotcdn.net");
        assert_eq!(duplicate.game_name, Some("League of Legends"));
        assert!(!duplicate.first_observation);

        let unknown = counters.observe("future.dyn.riotcdn.net");
        assert_eq!(unknown.game_name, None);
        assert_eq!(unknown.patchline, None);
        assert!(unknown.first_observation);

        let tft = counters.observe("teamfighttactics.dyn.riotcdn.net");
        assert_eq!(tft.game_name, Some("Teamfight Tactics"));
        assert!(tft.first_observation);

        counters.observe("");
        counters.observe("-");

        assert_eq!(counters.processed(), 3);
        assert_eq!(counters.mapped(), 2);
    }
}
