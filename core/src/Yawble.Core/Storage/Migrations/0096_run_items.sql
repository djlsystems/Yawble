-- 0096 every item a run carries, in the order the run was given them: position 0 is the run's causation_seq, the rest
-- are the items batched with it (runs.items counts them). pending_deliveries rows go at the run's end, so without this a
-- batched run would keep only its first item. A run's items go with it (ON DELETE CASCADE), however the run is deleted.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TABLE run_items (
    run_id   INTEGER NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
    position INTEGER NOT NULL CHECK (position >= 0),
    seq      INTEGER NOT NULL,
    PRIMARY KEY (run_id, position)
) STRICT;
