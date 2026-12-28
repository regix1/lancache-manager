// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! The external database form saves the host, port, database, user and password that a connection
//! accepted. When the start script is refused that file, it leaves the user, port and database of the
//! container's template in the environment (`scripts/postgres-setup.sh`, the export block), while the
//! programs the app starts can read the file. A password taken from the file belongs to the user, port
//! and database beside it, so a template value must give way to them and an operator's own value stays.

use std::fs;
use std::process::Command;

const SAVED: &str = r#"{"username":"appuser","password":"form-password","host":"db.example.invalid","port":5433,"database":"appdb"}"#;

const CONNECTION_VARS: [&str; 6] = [
    "DATABASE_URL",
    "POSTGRES_HOST",
    "POSTGRES_PORT",
    "POSTGRES_USER",
    "POSTGRES_PASSWORD",
    "POSTGRES_DB",
];

#[test]
fn a_saved_password_is_used_with_the_user_port_and_database_saved_beside_it() {
    let temp = tempfile::tempdir().unwrap();
    let credentials = temp.path().join("postgres-credentials.json");
    fs::write(&credentials, SAVED).unwrap();
    let logs = temp.path().join("logs");
    fs::create_dir(&logs).unwrap();

    let user = ("POSTGRES_USER", "lancache");
    let port = ("POSTGRES_PORT", "5432");
    let database = ("POSTGRES_DB", "lancache");
    let starts = [
        (
            "the template's values",
            vec![user, port, database],
            "port 5433 database appdb user appuser",
        ),
        ("no values", vec![], "port 5433 database appdb user appuser"),
        (
            "an operator's own user",
            vec![("POSTGRES_USER", "carl"), port, database],
            "port 5433 database appdb user carl",
        ),
        (
            "an operator's own port",
            vec![user, ("POSTGRES_PORT", "6001"), database],
            "port 6001 database appdb user appuser",
        ),
        (
            "an operator's own database",
            vec![user, port, ("POSTGRES_DB", "games")],
            "port 5433 database games user appuser",
        ),
        (
            "an operator's own password",
            vec![
                user,
                port,
                database,
                ("POSTGRES_PASSWORD", "operator-password"),
            ],
            "port 5432 database lancache user lancache",
        ),
    ];

    let mut wrong = Vec::new();
    for (name, environment, expected) in starts {
        let mut program = Command::new(env!("CARGO_BIN_EXE_speed_tracker"));
        for variable in CONNECTION_VARS {
            program.env_remove(variable);
        }
        // The host name never resolves, so the program stops and prints the target it was sent to.
        let output = program
            .arg(&logs)
            .env("POSTGRES_MODE", "external")
            .env("POSTGRES_CREDENTIALS_PATH", &credentials)
            .envs(environment)
            .output()
            .unwrap();
        let printed = String::from_utf8_lossy(&output.stderr).into_owned();
        let target = printed
            .lines()
            .find_map(|line| line.trim().strip_prefix("Target: host db.example.invalid "))
            .unwrap_or_else(|| panic!("{name}: the program printed no target: {printed}"));
        if target != expected {
            wrong.push(format!(
                "{name}: signs in at {target} instead of {expected}"
            ));
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("; "));
}
