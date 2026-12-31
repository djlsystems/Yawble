-- 0133 cards an import left naming their backlog item by its number on the old computer. An item is numbered anew by an
-- import and a card's label was not, so the card counted as work of whatever item has the old number here. The import
-- renumbers the label now; this puts right the teams imported before, only where the data says which item a card means.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

-- Deliverables that began as an item's dispatch made on another computer: the first message names the item and there is no
-- history row, which every dispatch made here has. number is the label's number as that message wrote it.
CREATE TEMP TABLE carried_0133 AS
SELECT id AS deliverable, team_id, CAST(digits AS INTEGER) AS number
  FROM (SELECT h.id, h.team_id,
               CASE WHEN substr(trim(json_extract(m.payload, '$.item')), 1, 1) IN ('B', 'b')
                    THEN substr(trim(json_extract(m.payload, '$.item')), 2)
                    ELSE trim(json_extract(m.payload, '$.item')) END AS digits
          FROM deliverable_heads h
          JOIN messages m ON m.seq = h.id
         WHERE CASE WHEN json_valid(m.payload) THEN json_type(m.payload, '$.item') END = 'text'
           AND NOT EXISTS (SELECT 1 FROM backlog_dispatches d WHERE d.deliverable = h.id))
 WHERE digits <> '' AND digits NOT GLOB '*[^0-9]*' AND length(digits) <= 18;

-- The proof: an item of the team still points at such a deliverable, so it is the one the message names by its old number.
CREATE TEMP TABLE proof_0133 AS
SELECT c.deliverable, c.team_id, i.id AS item, i.id - c.number AS moved_by
  FROM carried_0133 c
  JOIN backlog_items i ON i.dispatched_deliverable = c.deliverable AND i.team_id = c.team_id;

-- An import moves every item of a team by the same number. It says what the team's other such deliverables began as,
-- only when all the team's proofs agree.
CREATE TEMP TABLE moved_0133 AS
SELECT team_id, min(moved_by) AS moved_by FROM proof_0133 GROUP BY team_id HAVING min(moved_by) = max(moved_by) AND min(moved_by) > 0;

-- The list of old numbers, saved from the same proof before any card is corrected. backlog_item_origins: which number an item
-- had in the file it came from (item_id goes to NULL when the item is deleted, the row stays); how = 'import' for a row an
-- import wrote, 'derived' for one worked out here, with no import time. backlog_text_numbers: an old number that stood in an
-- item's title or spec when it was imported, and how often; it goes with the item.
CREATE TABLE backlog_item_origins (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    item_id     INTEGER NULL REFERENCES backlog_items(id) ON DELETE SET NULL,
    team_id     INTEGER NOT NULL,
    was_number  INTEGER NOT NULL,
    import_uid  TEXT    NOT NULL,
    source_team TEXT    NULL,
    imported_at TEXT    NULL,
    how         TEXT    NOT NULL DEFAULT 'import' CHECK (how IN ('import', 'derived')),
    UNIQUE (item_id, import_uid)
);
CREATE INDEX ix_backlog_item_origins_team_was ON backlog_item_origins (team_id, was_number);

CREATE TABLE backlog_text_numbers (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    item_id    INTEGER NOT NULL REFERENCES backlog_items(id) ON DELETE CASCADE,
    team_id    INTEGER NOT NULL,
    was_number INTEGER NOT NULL,
    import_uid TEXT    NOT NULL,
    times      INTEGER NOT NULL CHECK (times > 0),
    UNIQUE (item_id, was_number)
);
CREATE INDEX ix_backlog_text_numbers_team_was ON backlog_text_numbers (team_id, was_number);

-- Only a team whose proofs all agree has a list. Its items from the offset up to the highest item a card proves came with the
-- import; one above that may have been made here, so it gets no row. One uid per team stands for its import. No text marks.
CREATE TEMP TABLE origin_uid_0133 AS SELECT team_id, lower(hex(randomblob(16))) AS uid FROM moved_0133;
INSERT INTO backlog_item_origins (item_id, team_id, was_number, import_uid, source_team, imported_at, how)
SELECT i.id, i.team_id, i.id - m.moved_by, u.uid, NULL, NULL, 'derived'
  FROM moved_0133 m
  JOIN origin_uid_0133 u ON u.team_id = m.team_id
  JOIN (SELECT team_id, max(item) AS top FROM proof_0133 GROUP BY team_id) p ON p.team_id = m.team_id
  JOIN backlog_items i ON i.team_id = m.team_id AND i.id > m.moved_by AND i.id <= p.top;
DROP TABLE origin_uid_0133;
CREATE TEMP TABLE fix_0133 AS
SELECT c.deliverable, c.team_id, c.number, coalesce(p.item, i.id) AS item
  FROM carried_0133 c
  LEFT JOIN proof_0133 p ON p.deliverable = c.deliverable AND p.moved_by > 0
  LEFT JOIN moved_0133 o ON o.team_id = c.team_id
  LEFT JOIN backlog_items i ON i.id = c.number + o.moved_by AND i.team_id = c.team_id
 WHERE coalesce(p.item, i.id) IS NOT NULL;

-- Only a card of such a deliverable that names the old number of its item. Every other card stays as it is: one made here
-- since the import has the new number, and for one of another item or another deliverable nothing tells where it was made.
UPDATE board_cards
   SET item = (SELECT printf('B%03d', f.item) FROM fix_0133 f WHERE f.deliverable = board_cards.deliverable)
 WHERE EXISTS (SELECT 1 FROM fix_0133 f
                WHERE f.deliverable = board_cards.deliverable AND f.team_id = board_cards.team_id
                  AND f.number = CAST(CASE WHEN substr(trim(board_cards.item), 1, 1) IN ('B', 'b')
                                           THEN substr(trim(board_cards.item), 2) ELSE trim(board_cards.item) END AS INTEGER)
                  AND CASE WHEN substr(trim(board_cards.item), 1, 1) IN ('B', 'b')
                           THEN substr(trim(board_cards.item), 2) ELSE trim(board_cards.item) END NOT GLOB '*[^0-9]*');

DROP TABLE fix_0133;
DROP TABLE moved_0133;
DROP TABLE proof_0133;
DROP TABLE carried_0133;
