-- 0073 time indexes for the two tables the All activity log reads by time without one.
--
-- The All activity log reads each of its tables for one stretch of time (Logs/LogService.cs, Query) and logs.tail
-- reads them from a time on. A run is dated by its end once it has ended, by its start while it runs
-- (COALESCE(ended_at, started_at), Logs/LogSources.cs): ix_run_records_at is over that very expression, so the read
-- finds a stretch of runs without reading every run. ix_integration_asks_at does the same for the asked tool calls.
-- Append-only: never edit this file once shipped; change the schema in a later numbered step.

CREATE INDEX ix_run_records_at ON run_records(COALESCE(ended_at, started_at));
CREATE INDEX ix_integration_asks_at ON integration_asks(at);
