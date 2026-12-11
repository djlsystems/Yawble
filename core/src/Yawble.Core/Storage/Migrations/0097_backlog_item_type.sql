-- 0097 every backlog item has a type: what kind of work it is, one of Fix, Feature, Infrastructure, Research or Other
-- (canonical spelling). Every item already there, live and archived, becomes Other.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE backlog_items ADD COLUMN type TEXT NOT NULL DEFAULT 'Other'
    CHECK (type IN ('Fix', 'Feature', 'Infrastructure', 'Research', 'Other'));
