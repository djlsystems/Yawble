-- 0110 the Kill Switch hold: one row while the organization's Kill Switch keeps every team paused on this computer.
-- Set by computer.killSwitch with hold, cleared by computer.killSwitchOn. Survives a restart.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TABLE kill_switch_hold (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    held_at TEXT NOT NULL
);
