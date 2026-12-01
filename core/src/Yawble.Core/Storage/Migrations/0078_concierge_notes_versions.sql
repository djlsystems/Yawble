-- 0078 every write of the Concierge's notes is kept as a version the person can read and restore (Settings > Concierge).
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- version: increases with every write; the newest is the notes now (concierge_notes keeps the text the prompt reads).
-- writer: 'concierge' (notes_write) or 'person' (a restore in Settings). The newest 50 are kept.
CREATE TABLE concierge_notes_versions (
    version INTEGER PRIMARY KEY AUTOINCREMENT,
    text    TEXT    NOT NULL,
    writer  TEXT    NOT NULL,
    at      TEXT    NOT NULL
) STRICT;

-- The notes as they are now become the first version.
INSERT INTO concierge_notes_versions (text, writer, at)
    SELECT text, 'concierge', updated_at FROM concierge_notes WHERE id = 1 AND text <> '';
