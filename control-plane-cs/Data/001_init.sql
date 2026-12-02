PRAGMA journal_mode = WAL;
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS machines (
    id                      TEXT PRIMARY KEY,
    display_id              TEXT NOT NULL,
    asset_tag               TEXT,
    serial_number           TEXT,
    board_serial            TEXT,
    hardware_fingerprint    TEXT UNIQUE,
    hostname                TEXT NOT NULL,
    stage                   TEXT NOT NULL DEFAULT 'DISCOVERED'
                            CHECK (stage IN ('DISCOVERED', 'BENCHED', 'SELLABLE')),
    is_protected            INTEGER NOT NULL DEFAULT 0,
    is_watch                INTEGER NOT NULL DEFAULT 0,
    agent_os                TEXT DEFAULT 'unknown',
    ip_address              TEXT,
    mac_address             TEXT UNIQUE,
    vendor                  TEXT,
    model                   TEXT,
    cpu_model               TEXT,
    cpu_tdp_w               REAL,
    ram_total_gb            REAL,
    online_status           TEXT NOT NULL DEFAULT 'NEVER_CONTACTED'
                            CHECK (online_status IN ('ONLINE', 'NOT_ANSWERING', 'NEVER_CONTACTED')),
    last_seen_at            DATETIME,
    last_run_at             DATETIME,
    missed_polls            INTEGER NOT NULL DEFAULT 0,
    discovered_at           DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at              DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS machine_specs (
    machine_id      TEXT PRIMARY KEY REFERENCES machines(id) ON DELETE CASCADE,
    bios_version    TEXT,
    motherboard     TEXT,
    ram_slots_json  TEXT,
    storage_json    TEXT,
    nics_json       TEXT,
    os_license_info TEXT,
    inventory_notes TEXT,
    collected_at    DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS benchmark_runs (
    id                          INTEGER PRIMARY KEY AUTOINCREMENT,
    machine_id                  TEXT NOT NULL REFERENCES machines(id) ON DELETE CASCADE,
    run_type                    TEXT NOT NULL DEFAULT 'STRESS'
                                CHECK (run_type IN ('STRESS', 'INVENTORY_ONLY')),
    agent_runtime               TEXT NOT NULL,
    workload_isa                TEXT,
    started_at                  DATETIME NOT NULL,
    finished_at                 DATETIME,
    status                      TEXT NOT NULL CHECK (status IN ('RUNNING', 'COMPLETED', 'FAILED', 'ABORTED')),
    peak_temp_c                 REAL,
    steady_temp_c               REAL,
    tj_max_c                    REAL,
    ambient_temp_c              REAL,
    ambient_source              TEXT DEFAULT 'default_fallback'
                                CHECK (ambient_source IN ('usb_sensor', 'manual_override', 'default_fallback')),
    power_telemetry_available   INTEGER NOT NULL DEFAULT 1,
    sustained_power_w           REAL,
    pl1_power_limit_w           REAL,
    thermal_resistance_kw       REAL,
    cooler_capacity_w           REAL
);

CREATE TABLE IF NOT EXISTS benchmark_telemetry_series (
    run_id                  INTEGER PRIMARY KEY REFERENCES benchmark_runs(id) ON DELETE CASCADE,
    sample_interval_ms      INTEGER NOT NULL DEFAULT 1000,
    telemetry_series_json   TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS policies (
    id                          INTEGER PRIMARY KEY AUTOINCREMENT,
    name                        TEXT NOT NULL UNIQUE,
    max_temp_margin_c           REAL NOT NULL DEFAULT 10.0,
    capacity_ceiling_margin_c   REAL NOT NULL DEFAULT 15.0,
    min_cooler_tdp_ratio        REAL NOT NULL DEFAULT 1.00,
    allow_sellable_without_rapl INTEGER NOT NULL DEFAULT 1,
    poll_interval_sec           INTEGER NOT NULL DEFAULT 90,
    bench_duration_sec          INTEGER NOT NULL DEFAULT 600,
    steady_window_sec           INTEGER NOT NULL DEFAULT 120,
    auto_protect_on_sellable    INTEGER NOT NULL DEFAULT 1,
    is_active                   INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS shop_settings (
    key         TEXT PRIMARY KEY,
    value       TEXT NOT NULL,
    updated_at  DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS audit_logs (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    machine_id      TEXT REFERENCES machines(id) ON DELETE SET NULL,
    actor           TEXT NOT NULL,
    action          TEXT NOT NULL,
    details         TEXT,
    created_at      DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE INDEX IF NOT EXISTS idx_machines_stage ON machines(stage);
CREATE INDEX IF NOT EXISTS idx_machines_serial ON machines(serial_number);
CREATE INDEX IF NOT EXISTS idx_machines_display_id ON machines(display_id);
CREATE INDEX IF NOT EXISTS idx_bench_machine_latest ON benchmark_runs(machine_id, finished_at DESC);
-- Databases created before this index existed can hold several RUNNING rows per machine.
UPDATE benchmark_runs
SET status = 'ABORTED', finished_at = COALESCE(finished_at, CURRENT_TIMESTAMP)
WHERE status = 'RUNNING'
  AND id NOT IN (SELECT MAX(id) FROM benchmark_runs WHERE status = 'RUNNING' GROUP BY machine_id);
CREATE UNIQUE INDEX IF NOT EXISTS idx_bench_one_running_per_machine ON benchmark_runs(machine_id) WHERE status = 'RUNNING';

INSERT OR IGNORE INTO policies (name) VALUES ('default');
