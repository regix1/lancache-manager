// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Blizzard named game cache removal bin.
//!
//! Thin wrapper over the shared named removal core: it pins the owning service
//! family to "blizzard", which accepts the one Blizzard service name the host passes as
//! `--service` (`blizzard`, `blizzard-eu`, `battlenet`), and delegates the entire removal
//! flow to `named_remove_core::run`.
//! All logic lives in `named_remove_core` (head) + `removal_core` (shared tail).

use anyhow::Result;

use lancache_processor::cancel;
use lancache_processor::named_remove_core;
#[tokio::main]
async fn main() -> Result<()> {
    cancel::install();
    named_remove_core::run("blizzard").await
}
