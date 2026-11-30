-- 0067 the code concierge: a script's chat with an agent that edits its working files.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- scripts.code_agent: the agent the person picked for this script's chat (a built-in's id or a custom agent's name);
-- NULL: the Concierge's default agent.
ALTER TABLE scripts ADD COLUMN code_agent TEXT NULL;

-- script_code_messages: the chat of one script, oldest first. role 'user' is the person's message, 'assistant' the
-- agent's account of one turn. For an assistant message: state is 'done', 'failed' or 'stopped', tools the tools the
-- agent used (JSON), changes the files the turn changed (JSON: added, changed, deleted, leftOut), saved_commit the
-- script's saved version when the turn's files landed, and undo 'ready' while Undo can put the working files back
-- as they were before that turn, 'undone' once it did. Deleting the script deletes its chat.
CREATE TABLE script_code_messages (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    script_id    INTEGER NOT NULL REFERENCES scripts(id) ON DELETE CASCADE,
    role         TEXT    NOT NULL CHECK (role IN ('user', 'assistant')),
    text         TEXT    NOT NULL,
    at           TEXT    NOT NULL,
    state        TEXT    NULL CHECK (state IN ('done', 'failed', 'stopped')),
    error        TEXT    NULL,
    cli          TEXT    NULL,
    tools        TEXT    NULL,
    changes      TEXT    NULL,
    saved_commit TEXT    NULL,
    undo         TEXT    NULL CHECK (undo IN ('ready', 'undone'))
) STRICT;
CREATE INDEX ix_script_code_messages_script ON script_code_messages(script_id, id);
