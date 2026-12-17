-- 0109 the stored description of the cloud-test-ref program, made once.
-- The program was made by a request and has no description, so its list showed the request's reason (naming a commit and cards).
-- Only a task of that name with no description and a request reason naming commit b6daba6 is given the text; a description
-- the person set, and every other task, is left as it is.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
UPDATE host_tasks
SET description = 'Run all of yawble-cloud''s server tests, including the SQL Server ones, for a commit, in a temporary worktree; it does not change your checkout.'
WHERE name = 'cloud-test-ref'
  AND (description IS NULL OR trim(description) = '')
  AND reason LIKE '%b6daba6%';
