-- 0127 when a Connection was confirmed at this computer's own window: the instant the person saved it, signed in to it, or made it here,
-- NULL when it was not. A team move that brings secrets by name writes one only into a confirmed Connection; every other one is listed to be
-- set again. Set by a person's new Connection, save or completed sign-in made at the window; cleared in the same transaction by a person's
-- save or sign-in from anywhere else that changes where the Connection leads (its name, kind, a plain field value, the set of its fields),
-- and by an entry (an API, an MCP server, a website, a mailbox, a host task) saved from anywhere else that starts to use it or leads elsewhere.
-- Token refreshes, a move's own secret write and a restore leave it as it is. It is never sent to the page and never put in a package.
-- Every Connection that exists when this step runs starts as NOT confirmed: nothing on the row says who made it, and a wrong guess would send a
-- secret to a stranger's address. The cost is one Save in the window per Connection.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.
ALTER TABLE connections ADD COLUMN confirmed_at TEXT NULL;
