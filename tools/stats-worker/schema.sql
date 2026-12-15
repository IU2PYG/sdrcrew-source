-- D1 table for the technical logs. Create once:  npx wrangler d1 create sdrcrew-diag   then paste the database_id into wrangler.toml and run
--   npx wrangler d1 execute sdrcrew-diag --remote --file=schema.sql
CREATE TABLE IF NOT EXISTS diag_logs (
  ts INTEGER NOT NULL,          -- upload time, ms since 1970
  id TEXT NOT NULL,             -- anonymous installation id
  session TEXT NOT NULL,
  kind TEXT NOT NULL,
  bytes INTEGER NOT NULL,
  country TEXT NOT NULL DEFAULT '',
  body TEXT NOT NULL            -- the redacted log text
);
CREATE INDEX IF NOT EXISTS diag_logs_ts ON diag_logs (ts);
