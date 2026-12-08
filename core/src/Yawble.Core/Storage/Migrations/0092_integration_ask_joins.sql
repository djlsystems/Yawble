-- 0092 runs that joined an ask already waiting for the person.
-- An agent that asks for a line identical to one of its team's asks still pending (same integration, same args exactly, same action
-- and repository) does not raise a second ask: it joins that one. One answer settles every run that joined, and each is woken.
-- integration_ask_joins: one row per joining call (the first asker stays on integration_asks), oldest first by id.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
CREATE TABLE integration_ask_joins (
    id            INTEGER PRIMARY KEY AUTOINCREMENT,
    ask_id        INTEGER NOT NULL REFERENCES integration_asks(id) ON DELETE CASCADE,
    at            TEXT    NOT NULL,
    member        TEXT    NOT NULL,
    deliverable   INTEGER NOT NULL,
    causation_seq INTEGER NOT NULL,
    reason        TEXT    NOT NULL
) STRICT;
CREATE INDEX ix_integration_ask_joins_ask ON integration_ask_joins(ask_id);
