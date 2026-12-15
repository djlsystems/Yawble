-- 0104 every Connection has a uid.
-- connections.uid: 16 bytes (a UUIDv7, big-endian), made once and never changed. A Connection belongs to the whole computer,
-- not to a team, so the team's export and move name it by this uid, never by its local id. The existing Connections' uids are
-- filled in by the migrator's code step for this migration (Connections.ConnectionUids.Backfill), in the same transaction.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE connections ADD COLUMN uid BLOB CHECK (uid IS NULL OR length(uid) = 16);
CREATE UNIQUE INDEX ux_connections_uid ON connections (uid);
