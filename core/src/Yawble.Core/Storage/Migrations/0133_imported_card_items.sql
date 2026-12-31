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
