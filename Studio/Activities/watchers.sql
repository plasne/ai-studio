CREATE TABLE IF NOT EXISTS activity_watchers (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  name text NOT NULL,
  kind text NOT NULL,
  team_id uuid REFERENCES teams,
  trigger text NOT NULL,
  seconds integer,
  event_type text,
  enabled boolean NOT NULL DEFAULT true,
  armed_at timestamptz NOT NULL DEFAULT statement_timestamp(),
  created_at timestamptz NOT NULL DEFAULT statement_timestamp(),
  updated_at timestamptz NOT NULL DEFAULT statement_timestamp(),
  retired_at timestamptz,
  CHECK (
    (trigger = 'event' AND seconds IS NULL AND event_type IS NOT NULL
       AND event_type IN ('requested','started','succeeded','failed','canceled','decision','completed','superseded',
         'ready','approval_requested','rejected'))
    OR (trigger = 'overdue' AND event_type IS NULL AND seconds IS NOT NULL AND seconds BETWEEN 1 AND 31536000)
  )
);
ALTER TABLE activity_watchers ADD COLUMN IF NOT EXISTS agent_id uuid REFERENCES agents;
ALTER TABLE activity_watchers ADD COLUMN IF NOT EXISTS action text NOT NULL DEFAULT 'notify'
  CHECK (action IN ('notify','create-task'));
CREATE INDEX IF NOT EXISTS activity_watchers_company ON activity_watchers(company_id, created_at, id)
  WHERE retired_at IS NULL;

CREATE TABLE IF NOT EXISTS activity_alerts (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  watcher_id uuid NOT NULL REFERENCES activity_watchers,
  watcher_name text NOT NULL,
  activity_id uuid NOT NULL REFERENCES activities,
  activity_title text NOT NULL,
  revision integer NOT NULL,
  trigger text NOT NULL CHECK (trigger IN ('event','overdue')),
  event_type text NOT NULL,
  event_id uuid REFERENCES activity_events,
  match_key text NOT NULL,
  evidence jsonb NOT NULL,
  message text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT statement_timestamp(),
  UNIQUE (watcher_id, activity_id, revision, match_key)
);
CREATE INDEX IF NOT EXISTS activity_alerts_company ON activity_alerts(company_id, created_at DESC, id DESC);
ALTER TABLE activity_alerts ADD COLUMN IF NOT EXISTS agent_id uuid REFERENCES agents;
ALTER TABLE activity_alerts ADD COLUMN IF NOT EXISTS follow_up_work_id uuid REFERENCES work;
CREATE INDEX IF NOT EXISTS activity_events_watcher_matching ON activity_events(company_id, event_type, occurred_at, id);
