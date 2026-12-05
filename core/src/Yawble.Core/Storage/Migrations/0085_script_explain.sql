-- 0085 the plain-language words of a script's Explain dialog, written by an agent from the script's saved version and
-- kept with the script. Append-only: never edit this file once shipped; change the schema in a later numbered step.
--
-- script_explanations: one row per script (deleted with it). code_hash names the saved files the words were written for
-- (ScriptExplain.CodeHash: each file's path and content, line endings normalised); words differ from the saved version
-- once it does. words: the checked JSON (ScriptExplainWords), never anything else the agent wrote. updated_at: ISO 8601 UTC.
CREATE TABLE script_explanations (
    script_id  INTEGER PRIMARY KEY REFERENCES scripts(id) ON DELETE CASCADE,
    code_hash  TEXT NOT NULL,
    words      TEXT NOT NULL,
    updated_at TEXT NOT NULL
) STRICT;
