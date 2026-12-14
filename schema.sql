CREATE TABLE IF NOT EXISTS companies (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  name text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS agents (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  name text NOT NULL,
  role text NOT NULL,
  responsibilities text NOT NULL DEFAULT '',
  parent_id uuid REFERENCES agents,
  created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS runners (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  name text NOT NULL,
  token_hash text NOT NULL UNIQUE,
  profiles jsonb NOT NULL DEFAULT '[]',
  repositories jsonb NOT NULL DEFAULT '[]',
  last_seen timestamptz,
  created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS work (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  agent_id uuid REFERENCES agents,
  parent_id uuid REFERENCES work,
  kind text NOT NULL CHECK (kind IN ('feature','issue','task','experiment')),
  title text NOT NULL,
  description text NOT NULL DEFAULT '',
  repository text,
  status text NOT NULL DEFAULT 'todo' CHECK (status IN ('todo','queued','running','review','done','blocked','canceled')),
  review_note text,
  created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS runs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  work_id uuid NOT NULL REFERENCES work,
  runner_id uuid NOT NULL REFERENCES runners,
  profile_id text NOT NULL,
  status text NOT NULL DEFAULT 'queued' CHECK (status IN ('queued','running','succeeded','failed','canceled','interrupted')),
  lease_token uuid,
  lease_until timestamptz,
  cancel_requested boolean NOT NULL DEFAULT false,
  logs text NOT NULL DEFAULT '',
  checkpoint jsonb,
  result text,
  error text,
  created_at timestamptz NOT NULL DEFAULT now()
);

ALTER TABLE work ADD COLUMN IF NOT EXISTS tracker text;
ALTER TABLE work ADD COLUMN IF NOT EXISTS tracker_id text;
ALTER TABLE work ADD COLUMN IF NOT EXISTS tracker_url text;
ALTER TABLE work ADD COLUMN IF NOT EXISTS tracker_state text;
CREATE UNIQUE INDEX IF NOT EXISTS work_tracker_item ON work(company_id,tracker,tracker_id);
CREATE UNIQUE INDEX IF NOT EXISTS one_active_run_per_work ON runs(work_id) WHERE status IN ('queued','running');
CREATE INDEX IF NOT EXISTS runner_queue ON runs(runner_id, created_at) WHERE status = 'queued';
CREATE INDEX IF NOT EXISTS run_lease ON runs(lease_until) WHERE status = 'running';
CREATE INDEX IF NOT EXISTS run_history ON runs(work_id, created_at DESC);

CREATE TABLE IF NOT EXISTS messages (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  from_type text NOT NULL CHECK (from_type IN ('agent','human')),
  from_id text NOT NULL,
  to_type text NOT NULL CHECK (to_type IN ('agent','human')),
  to_id text NOT NULL,
  body text NOT NULL,
  delivered_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS message_recipient ON messages(company_id, to_type, to_id, created_at);

CREATE TABLE IF NOT EXISTS reviews (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  work_id uuid NOT NULL REFERENCES work,
  decision text NOT NULL CHECK (decision IN ('approve','changes')),
  note text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS schedules (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  work_id uuid NOT NULL REFERENCES work,
  runner_id uuid NOT NULL REFERENCES runners,
  profile_id text NOT NULL,
  interval_minutes integer NOT NULL CHECK (interval_minutes BETWEEN 1 AND 43200),
  next_at timestamptz NOT NULL,
  enabled boolean NOT NULL DEFAULT true,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS schedules_due ON schedules(next_at) WHERE enabled;

ALTER TABLE runners ADD COLUMN IF NOT EXISTS revoked_at timestamptz;

ALTER TABLE runners ADD COLUMN IF NOT EXISTS built_in boolean NOT NULL DEFAULT false;

ALTER TABLE runners ADD COLUMN IF NOT EXISTS owner_node uuid;
DROP INDEX IF EXISTS built_in_runner_per_company;
CREATE UNIQUE INDEX IF NOT EXISTS built_in_runner_per_node ON runners(company_id, owner_node) WHERE built_in;

CREATE TABLE IF NOT EXISTS sync_identity (
  singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
  node_id uuid NOT NULL DEFAULT gen_random_uuid(),
  role text NOT NULL CHECK (role IN ('master','follower')),
  master_id uuid,
  master_origin text,
  epoch integer NOT NULL DEFAULT 1,
  synced_revision text,
  last_synced_at timestamptz,
  handoff jsonb
);
CREATE TABLE IF NOT EXISTS sync_outbox (
  id uuid PRIMARY KEY,
  path text NOT NULL,
  body jsonb NOT NULL,
  record jsonb NOT NULL,
  status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','applied','rejected')),
  error text,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE IF NOT EXISTS sync_receipts (
  id uuid PRIMARY KEY,
  status text NOT NULL CHECK (status IN ('applied','rejected')),
  error text
);


ALTER TABLE sync_identity ADD COLUMN IF NOT EXISTS cluster_id uuid;

ALTER TABLE runs ADD COLUMN IF NOT EXISTS account_profile_id text;
ALTER TABLE agents ADD COLUMN IF NOT EXISTS model_preferences jsonb NOT NULL DEFAULT '{}'::jsonb;
ALTER TABLE agents ADD COLUMN IF NOT EXISTS execution_worker boolean NOT NULL DEFAULT false;
ALTER TABLE agents ADD COLUMN IF NOT EXISTS execution_work_id uuid;
CREATE UNIQUE INDEX IF NOT EXISTS one_execution_worker_per_assignment ON agents(parent_id, execution_work_id)
  WHERE execution_worker AND execution_work_id IS NOT NULL;
ALTER TABLE runs ADD COLUMN IF NOT EXISTS worker_agent_id uuid REFERENCES agents;

CREATE TABLE IF NOT EXISTS context_entries (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  scope_agent_id uuid REFERENCES agents,
  kind text NOT NULL CHECK (kind IN ('memory','wiki','policy','reference')),
  title text NOT NULL,
  body text NOT NULL,
  source_ref text,
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS context_company_scope ON context_entries(company_id, scope_agent_id, updated_at DESC);
CREATE INDEX IF NOT EXISTS context_fulltext ON context_entries USING gin (
  to_tsvector('simple', title || ' ' || body)
);

CREATE TABLE IF NOT EXISTS agent_chat_routes (
  id uuid PRIMARY KEY REFERENCES agents,
  runner_id uuid NOT NULL REFERENCES runners,
  profile_id text NOT NULL
);

CREATE TABLE IF NOT EXISTS conversation_turns (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  agent_id uuid NOT NULL REFERENCES agents,
  runner_id uuid NOT NULL REFERENCES runners,
  profile_id text NOT NULL,
  status text NOT NULL DEFAULT 'queued' CHECK (status IN ('queued','running','succeeded','failed','canceled')),
  lease_token uuid,
  lease_until timestamptz,
  message_ids uuid[] NOT NULL DEFAULT '{}',
  error text,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS conversation_runner ON conversation_turns(runner_id,created_at) WHERE status='queued';

CREATE OR REPLACE FUNCTION studio_runner_profile_available(profiles jsonb, wanted text, conversation boolean)
RETURNS boolean LANGUAGE sql IMMUTABLE AS $$
    SELECT EXISTS (
        SELECT 1 FROM jsonb_array_elements(profiles) profile
        WHERE profile->>'id'=wanted AND (profile->>'harness'='demo' OR (
            profile->>'harness'='routing' AND (
                NOT conversation OR profile->'supportsConversation'='true'::jsonb
            )
        ))
    )
$$;

CREATE OR REPLACE FUNCTION studio_notify_work() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE scope_id uuid;
BEGIN
  IF TG_TABLE_NAME = 'messages' THEN
    scope_id := NEW.company_id;
  ELSE
    SELECT company_id INTO scope_id FROM runners WHERE id=NEW.runner_id;
  END IF;
  IF scope_id IS NOT NULL THEN
    PERFORM pg_notify('studio_runner_wake_' || md5(current_schema()), scope_id::text);
  END IF;
  RETURN NULL;
END
$$;
DROP TRIGGER IF EXISTS studio_runner_wake ON runs;
DROP TRIGGER IF EXISTS studio_message_wake ON messages;
DROP TRIGGER IF EXISTS studio_conversation_wake ON conversation_turns;
CREATE TRIGGER studio_runner_wake AFTER INSERT ON runs FOR EACH ROW EXECUTE FUNCTION studio_notify_work();
CREATE TRIGGER studio_message_wake AFTER INSERT ON messages FOR EACH ROW EXECUTE FUNCTION studio_notify_work();
CREATE TRIGGER studio_conversation_wake AFTER INSERT OR UPDATE OF runner_id,profile_id,status ON conversation_turns
  FOR EACH ROW WHEN (NEW.status='queued') EXECUTE FUNCTION studio_notify_work();

CREATE TABLE IF NOT EXISTS departments (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  parent_id uuid REFERENCES departments,
  name text NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS department_name_in_scope ON departments(company_id,parent_id,lower(name)) NULLS NOT DISTINCT;

CREATE TABLE IF NOT EXISTS teams (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  department_id uuid NOT NULL REFERENCES departments,
  name text NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS team_name_in_scope ON teams(department_id,lower(name));

CREATE TABLE IF NOT EXISTS roles (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  department_id uuid REFERENCES departments,
  name text NOT NULL,
  description text NOT NULL DEFAULT ''
);
CREATE UNIQUE INDEX IF NOT EXISTS role_name_in_scope ON roles(company_id,department_id,lower(name)) NULLS NOT DISTINCT;

ALTER TABLE agents ADD COLUMN IF NOT EXISTS team_id uuid REFERENCES teams;
ALTER TABLE agents ADD COLUMN IF NOT EXISTS role_id uuid REFERENCES roles;
ALTER TABLE agents ADD COLUMN IF NOT EXISTS team_ids uuid[];
ALTER TABLE agents ADD COLUMN IF NOT EXISTS role_ids uuid[];
ALTER TABLE context_entries ADD COLUMN IF NOT EXISTS scope_department_id uuid REFERENCES departments;
ALTER TABLE context_entries ADD COLUMN IF NOT EXISTS scope_team_id uuid REFERENCES teams;
ALTER TABLE context_entries ADD COLUMN IF NOT EXISTS scope_role_id uuid REFERENCES roles;
ALTER TABLE companies ADD COLUMN IF NOT EXISTS context_repo_alias text;
ALTER TABLE companies ADD COLUMN IF NOT EXISTS context_repo_revision text;
ALTER TABLE runs ADD COLUMN IF NOT EXISTS company_repo_alias text;
ALTER TABLE runs ADD COLUMN IF NOT EXISTS company_repo_revision text;

CREATE TABLE IF NOT EXISTS company_context_locations (
  company_id uuid PRIMARY KEY,
  alias text NOT NULL,
  path text NOT NULL
);

CREATE TABLE IF NOT EXISTS company_work_repositories (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  alias text NOT NULL,
  UNIQUE(company_id,alias)
);

ALTER TABLE company_work_repositories ADD COLUMN IF NOT EXISTS sparse_paths jsonb;
ALTER TABLE company_work_repositories ADD COLUMN IF NOT EXISTS tracker_repository text;

CREATE TABLE IF NOT EXISTS context_policy_proposals (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  context_id uuid NOT NULL,
  run_id uuid NOT NULL REFERENCES runs,
  agent_id uuid NOT NULL REFERENCES agents,
  title text NOT NULL,
  proposed_body text NOT NULL,
  reason text NOT NULL,
  base_digest text NOT NULL,
  status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','applied','dismissed')),
  created_at timestamptz NOT NULL DEFAULT now(),
  decided_at timestamptz
);
CREATE UNIQUE INDEX IF NOT EXISTS policy_proposal_run_dedup ON context_policy_proposals(run_id,context_id,md5(proposed_body));

CREATE TABLE IF NOT EXISTS activity_people (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  name text NOT NULL,
  token_hash text NOT NULL UNIQUE,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE IF NOT EXISTS activity_person_roles (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  person_id uuid NOT NULL REFERENCES activity_people,
  role_id uuid NOT NULL REFERENCES roles,
  team_id uuid REFERENCES teams,
  UNIQUE NULLS NOT DISTINCT (person_id,role_id,team_id)
);
CREATE INDEX IF NOT EXISTS activity_person_roles_by_role ON activity_person_roles(role_id,team_id);

CREATE TABLE IF NOT EXISTS activity_workflows (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  team_id uuid REFERENCES teams,
  kind text NOT NULL,
  name text NOT NULL,
  version integer NOT NULL DEFAULT 1,
  steps jsonb NOT NULL,
  active boolean NOT NULL DEFAULT true,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS active_activity_workflow
  ON activity_workflows(company_id,kind,team_id) NULLS NOT DISTINCT WHERE active;

CREATE TABLE IF NOT EXISTS activities (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  team_id uuid REFERENCES teams,
  kind text NOT NULL,
  title text NOT NULL,
  source_type text NOT NULL,
  source_id uuid,
  workflow_id uuid REFERENCES activity_workflows,
  revision integer NOT NULL DEFAULT 1,
  step_index integer NOT NULL DEFAULT 0,
  status text NOT NULL CHECK (status IN ('pending','awaiting_approval','ready','running','succeeded','failed','canceled','rejected')),
  reference text,
  evidence jsonb NOT NULL DEFAULT '{}',
  checks jsonb NOT NULL DEFAULT '{}',
  started_at timestamptz,
  finished_at timestamptz,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE(source_type,source_id)
);
CREATE INDEX IF NOT EXISTS activities_company_status ON activities(company_id,status,created_at DESC);
CREATE INDEX IF NOT EXISTS activities_running_time ON activities(started_at) WHERE status='running';

CREATE TABLE IF NOT EXISTS activity_events (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  activity_id uuid NOT NULL REFERENCES activities,
  revision integer NOT NULL,
  event_type text NOT NULL,
  occurred_at timestamptz NOT NULL DEFAULT now(),
  evidence jsonb NOT NULL DEFAULT '{}'
);
CREATE INDEX IF NOT EXISTS activity_events_company_time ON activity_events(company_id,occurred_at,id);
CREATE INDEX IF NOT EXISTS activity_events_activity ON activity_events(activity_id,occurred_at,id);

CREATE TABLE IF NOT EXISTS activity_decisions (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  activity_id uuid NOT NULL REFERENCES activities,
  revision integer NOT NULL,
  step_id text NOT NULL,
  person_id uuid NOT NULL REFERENCES activity_people,
  decision text NOT NULL CHECK(decision IN ('approve','reject')),
  note text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now(),
  UNIQUE(activity_id,revision,step_id)
);

ALTER TABLE activity_people ADD COLUMN IF NOT EXISTS revoked_at timestamptz;

CREATE TABLE IF NOT EXISTS chat_threads (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  title text NOT NULL,
  updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE TABLE IF NOT EXISTS chat_members (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  thread_id uuid NOT NULL REFERENCES chat_threads,
  kind text NOT NULL CHECK (kind IN ('human','agent')),
  participant text NOT NULL,
  UNIQUE(thread_id,kind,participant)
);
CREATE INDEX IF NOT EXISTS chat_member_lookup ON chat_members(kind,participant,thread_id);
ALTER TABLE chat_members ADD COLUMN IF NOT EXISTS hidden_through_at timestamptz;
ALTER TABLE chat_members ADD COLUMN IF NOT EXISTS hidden_through_post uuid;
CREATE TABLE IF NOT EXISTS chat_posts (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  thread_id uuid NOT NULL REFERENCES chat_threads,
  kind text NOT NULL CHECK (kind IN ('human','agent')),
  author text NOT NULL,
  author_name text NOT NULL,
  body text NOT NULL,
  created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE INDEX IF NOT EXISTS chat_post_history ON chat_posts(thread_id,created_at DESC,id DESC);
ALTER TABLE chat_members ADD COLUMN IF NOT EXISTS hidden_at timestamptz;
CREATE TABLE IF NOT EXISTS chat_operations (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  actor text NOT NULL,
  operation_id uuid NOT NULL,
  fingerprint text NOT NULL,
  result jsonb NOT NULL,
  UNIQUE(company_id,actor,operation_id)
);

-- Local staging expires independently of the replicated chat tables.
CREATE TABLE IF NOT EXISTS chat_image_uploads (
  company_id uuid NOT NULL,
  actor text NOT NULL,
  id uuid NOT NULL,
  destination_id uuid NOT NULL,
  destination_kind text NOT NULL CHECK (destination_kind IN ('draft','thread')),
  file_name text NOT NULL,
  content_type text NOT NULL CHECK (content_type IN ('image/png','image/jpeg','image/webp')),
  byte_count integer NOT NULL CHECK (byte_count BETWEEN 1 AND 10000000),
  contents bytea NOT NULL DEFAULT '',
  expires_at timestamptz NOT NULL,
  PRIMARY KEY (company_id,actor,id),
  CHECK (octet_length(contents) <= byte_count)
);
CREATE INDEX IF NOT EXISTS chat_image_upload_scope
  ON chat_image_uploads(company_id,actor,destination_id,destination_kind);
CREATE INDEX IF NOT EXISTS chat_image_upload_expiry ON chat_image_uploads(expires_at);
ALTER TABLE chat_posts ADD COLUMN IF NOT EXISTS wake_agents uuid[] NOT NULL DEFAULT '{}';
ALTER TABLE chat_posts ADD COLUMN IF NOT EXISTS reply_agents uuid[] NOT NULL DEFAULT '{}';

CREATE TABLE IF NOT EXISTS chat_post_receipts (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  company_id uuid NOT NULL REFERENCES companies,
  actor text NOT NULL,
  operation_id uuid NOT NULL,
  fingerprint text NOT NULL,
  thread_id uuid NOT NULL REFERENCES chat_threads,
  post_id uuid NOT NULL UNIQUE REFERENCES chat_posts,
  UNIQUE(company_id,actor,operation_id)
);

ALTER TABLE chat_post_receipts ADD COLUMN IF NOT EXISTS first_message boolean NOT NULL DEFAULT false;
DO $$
BEGIN
  IF to_regclass('chat_first_messages') IS NOT NULL THEN
    INSERT INTO chat_post_receipts(company_id,actor,operation_id,fingerprint,thread_id,post_id,first_message)
      SELECT company_id,actor,operation_id,fingerprint,thread_id,post_id,true FROM chat_first_messages
      ON CONFLICT DO NOTHING;
  END IF;
END
$$;

ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS chat_thread_id uuid REFERENCES chat_threads;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS chat_post_id uuid REFERENCES chat_posts;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS chat_reply_requested boolean NOT NULL DEFAULT true;
DROP INDEX IF EXISTS conversation_active_agent;
CREATE UNIQUE INDEX IF NOT EXISTS conversation_chat_response ON conversation_turns(agent_id,chat_post_id) WHERE chat_post_id IS NOT NULL;

ALTER TABLE runs ADD COLUMN IF NOT EXISTS parent_brief text;
ALTER TABLE runs ADD COLUMN IF NOT EXISTS worker_assignment jsonb;

CREATE TABLE IF NOT EXISTS conversation_jobs (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  origin_turn_id uuid NOT NULL REFERENCES conversation_turns,
  action text NOT NULL,
  arguments jsonb NOT NULL,
  fingerprint text NOT NULL,
  status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','running','succeeded','failed')),
  lease_token uuid,
  lease_until timestamptz,
  result jsonb,
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  UNIQUE (origin_turn_id, action, fingerprint)
);
CREATE INDEX IF NOT EXISTS conversation_jobs_pending ON conversation_jobs(created_at)
  WHERE status IN ('pending','running');
-- Deferral lets the sync transaction restore the originating turns and jobs together.
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS tool_job_id uuid
  REFERENCES conversation_jobs DEFERRABLE INITIALLY DEFERRED;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS tool_attempts integer NOT NULL DEFAULT 0;
CREATE UNIQUE INDEX IF NOT EXISTS conversation_tool_completion ON conversation_turns(tool_job_id)
  WHERE tool_job_id IS NOT NULL;
DROP INDEX IF EXISTS conversation_active_direct_agent;
CREATE UNIQUE INDEX IF NOT EXISTS conversation_active_direct_request ON conversation_turns(agent_id)
  WHERE status IN ('queued','running') AND chat_thread_id IS NULL AND tool_job_id IS NULL;

CREATE TABLE IF NOT EXISTS pull_request_watches (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  agent_id uuid NOT NULL REFERENCES agents,
  scope_id uuid NOT NULL,
  origin_turn_id uuid NOT NULL REFERENCES conversation_turns,
  repository text NOT NULL,
  number integer NOT NULL CHECK (number > 0),
  interval_seconds integer NOT NULL CHECK (interval_seconds BETWEEN 30 AND 3600),
  active boolean NOT NULL,
  next_at timestamptz NOT NULL,
  snapshot jsonb NOT NULL,
  UNIQUE(agent_id,scope_id,repository,number)
);
CREATE INDEX IF NOT EXISTS pull_request_watch_due ON pull_request_watches(next_at) WHERE active;

ALTER TABLE chat_posts ADD COLUMN IF NOT EXISTS work_delegation jsonb;

ALTER TABLE roles ADD COLUMN IF NOT EXISTS worker_eligible boolean;

-- Nullable metadata lets older cluster snapshots populate conversation_turns without these fields.
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS reply_attempt integer;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS reply_sequence integer;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS reply_revision integer;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS reply_partial text;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS reply_events jsonb;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS reply_failure text;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS reply_finished_at timestamptz;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS reply_retry_blocked boolean;
ALTER TABLE conversation_turns ADD COLUMN IF NOT EXISTS final_chat_post_id uuid REFERENCES chat_posts;
CREATE INDEX IF NOT EXISTS conversation_thread_replies ON conversation_turns(chat_thread_id,created_at DESC,id)
  WHERE chat_reply_requested OR tool_job_id IS NOT NULL;

CREATE OR REPLACE FUNCTION studio_chat_reply_state(turn_status text, partial text, final_post uuid, sequence integer)
RETURNS text LANGUAGE sql IMMUTABLE AS $$
  SELECT CASE turn_status
    WHEN 'running' THEN CASE WHEN COALESCE(partial,'')='' THEN 'working' ELSE 'responding' END
    WHEN 'succeeded' THEN CASE WHEN final_post IS NOT NULL OR sequence IS NULL THEN 'completed' ELSE 'no_reply' END
    ELSE turn_status
  END
$$;

CREATE OR REPLACE FUNCTION studio_capture_chat_reply() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
  previous_text text := COALESCE(OLD.reply_partial,'');
  next_text text := COALESCE(NEW.reply_partial,'');
  text_update text;
  text_mode text;
  history jsonb := COALESCE(OLD.reply_events,'[]'::jsonb);
BEGIN
  IF (OLD.status, OLD.reply_attempt, previous_text, OLD.final_chat_post_id, OLD.reply_failure)
    IS NOT DISTINCT FROM (NEW.status, NEW.reply_attempt, next_text, NEW.final_chat_post_id, NEW.reply_failure) THEN
    RETURN NEW;
  END IF;

  IF NEW.status IS DISTINCT FROM OLD.status THEN
    NEW.reply_finished_at := CASE WHEN NEW.status IN ('succeeded','failed','canceled') THEN now() END;
  END IF;
  NEW.reply_sequence := COALESCE(OLD.reply_sequence,0)+1;
  IF previous_text <> next_text THEN
    IF starts_with(next_text,previous_text) AND OLD.reply_attempt IS NOT DISTINCT FROM NEW.reply_attempt THEN
      text_mode := 'append';
      text_update := substr(next_text,char_length(previous_text)+1);
    ELSE
      text_mode := 'replace';
      text_update := next_text;
    END IF;
  END IF;
  IF jsonb_array_length(history) >= 32 THEN
    history := history - 0;
  END IF;
  NEW.reply_events := history || jsonb_build_array(jsonb_build_object(
    'sequence',NEW.reply_sequence,'attempt',COALESCE(NEW.reply_attempt,1),
    'state',studio_chat_reply_state(NEW.status,next_text,NEW.final_chat_post_id,NEW.reply_sequence),
    'textMode',text_mode,'text',text_update,'finalPostId',NEW.final_chat_post_id,'failureCode',NEW.reply_failure));
  RETURN NEW;
END $$;

DROP TRIGGER IF EXISTS studio_chat_reply_event ON conversation_turns;
CREATE TRIGGER studio_chat_reply_event
  BEFORE UPDATE OF status,reply_attempt,reply_partial,final_chat_post_id,reply_failure ON conversation_turns
  FOR EACH ROW WHEN (NEW.chat_thread_id IS NOT NULL AND (NEW.chat_reply_requested OR NEW.tool_job_id IS NOT NULL))
  EXECUTE FUNCTION studio_capture_chat_reply();

-- The metadata follows Chat history snapshots. The data is copied in bounded chunks.
CREATE TABLE IF NOT EXISTS chat_post_images (
  id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
  post_id uuid NOT NULL REFERENCES chat_posts ON DELETE CASCADE,
  position integer NOT NULL CHECK (position BETWEEN 1 AND 4),
  file_name text NOT NULL,
  content_type text NOT NULL,
  byte_count integer NOT NULL CHECK (byte_count BETWEEN 1 AND 10000000),
  UNIQUE(post_id,position)
);
CREATE TABLE IF NOT EXISTS chat_image_contents (
  id uuid PRIMARY KEY,
  contents bytea NOT NULL CHECK (octet_length(contents) BETWEEN 1 AND 10000000)
);
