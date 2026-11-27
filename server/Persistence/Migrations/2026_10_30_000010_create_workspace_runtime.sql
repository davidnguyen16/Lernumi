create table "workspaces" ("id" uuid not null, "name" varchar(120) not null, "last_opened_at" timestamp(0) with time zone null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "workspaces" add primary key ("id");

create table "personal_workspaces" ("workspace_id" uuid not null, "user_id" uuid not null);

alter table "personal_workspaces" add constraint "personal_workspaces_workspace_id_foreign" foreign key ("workspace_id") references "workspaces" ("id") on delete cascade;

alter table "personal_workspaces" add constraint "personal_workspaces_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete cascade;

alter table "personal_workspaces" add primary key ("workspace_id");

create table "assignment_workspaces" ("workspace_id" uuid not null, "attempt_id" uuid not null);

alter table "assignment_workspaces" add constraint "assignment_workspaces_workspace_id_foreign" foreign key ("workspace_id") references "workspaces" ("id") on delete cascade;

alter table "assignment_workspaces" add constraint "assignment_workspaces_attempt_id_foreign" foreign key ("attempt_id") references "assessment_attempts" ("id") on delete restrict;

alter table "assignment_workspaces" add primary key ("workspace_id");

alter table "assignment_workspaces" add constraint "assignment_workspaces_attempt_id_unique" unique ("attempt_id");

create table "documents" ("id" uuid not null, "workspace_id" uuid not null, "name" varchar(255) not null, "parent_folder_id" uuid null, "entry_kind" varchar(10) not null, "content_hash" char(64) null, "content_key" varchar(255) null, "mime_type" varchar(150) null, "size_bytes" integer null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "documents" add constraint "documents_workspace_id_foreign" foreign key ("workspace_id") references "workspaces" ("id") on delete cascade;

alter table "documents" add constraint "documents_workspace_id_id_unique" unique ("workspace_id", "id");

alter table "documents" add constraint "documents_workspace_id_parent_folder_id_foreign" foreign key ("workspace_id", "parent_folder_id") references "documents" ("workspace_id", "id") on delete cascade;

alter table "documents" add primary key ("id");

CREATE UNIQUE INDEX documents_sibling_name_unique ON documents (workspace_id, parent_folder_id, name) NULLS NOT DISTINCT;

ALTER TABLE documents ADD CONSTRAINT documents_kind_check CHECK (entry_kind IN ('FILE','FOLDER')), ADD CONSTRAINT documents_not_self_parent CHECK (id <> parent_folder_id);

create table "assignment_work_sessions" ("id" uuid not null, "assignment_workspace_id" uuid not null, "tool_id" uuid not null, "tool_version_id" uuid not null, "user_id" uuid not null, "start_at" timestamp(3) with time zone not null, "end_at" timestamp(3) with time zone null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "assignment_work_sessions" add constraint "assignment_work_sessions_assignment_workspace_id_foreign" foreign key ("assignment_workspace_id") references "assignment_workspaces" ("workspace_id") on delete cascade;

alter table "assignment_work_sessions" add constraint "assignment_work_sessions_tool_id_foreign" foreign key ("tool_id") references "tools" ("id") on delete restrict;

alter table "assignment_work_sessions" add constraint "assignment_work_sessions_tool_version_id_foreign" foreign key ("tool_version_id") references "tool_versions" ("id") on delete restrict;

alter table "assignment_work_sessions" add constraint "assignment_work_sessions_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete restrict;

alter table "assignment_work_sessions" add constraint "assignment_work_sessions_tool_version_id_tool_id_foreign" foreign key ("tool_version_id", "tool_id") references "tool_versions" ("id", "tool_id") on delete restrict;

alter table "assignment_work_sessions" add primary key ("id");

create table "event_batches" ("id" uuid not null, "assignment_work_session_id" uuid not null, "client_batch_id" uuid not null, "seq_start" integer not null, "seq_end" integer not null, "client_at" timestamp(3) with time zone not null, "received_at" timestamp(3) with time zone not null, "events" jsonb not null, "payload_hash" char(64) not null, "previous_chain_hash" char(64) null, "chain_hash" char(64) not null);

alter table "event_batches" add constraint "event_batches_assignment_work_session_id_foreign" foreign key ("assignment_work_session_id") references "assignment_work_sessions" ("id") on delete cascade;

alter table "event_batches" add constraint "event_batches_assignment_work_session_id_client_batch_id_unique" unique ("assignment_work_session_id", "client_batch_id");

alter table "event_batches" add constraint "event_batches_assignment_work_session_id_seq_start_unique" unique ("assignment_work_session_id", "seq_start");

alter table "event_batches" add primary key ("id");

ALTER TABLE event_batches ADD CONSTRAINT event_sequence_range CHECK (seq_start >= 0 AND seq_end >= seq_start), ADD CONSTRAINT event_count_matches CHECK (jsonb_typeof(events) = 'array' AND jsonb_array_length(events) = seq_end - seq_start + 1);

create table "tool_runtime_sessions" ("id" uuid not null, "user_id" uuid not null, "login_session_id" varchar(255) null, "role_assignment_id" uuid null, "workspace_id" uuid not null, "tool_id" uuid not null, "tool_version_id" uuid not null, "work_session_id" uuid null, "mode" varchar(20) not null, "read_only" boolean not null, "capabilities" jsonb not null, "expires_at" timestamp(0) with time zone not null, "revoked_at" timestamp(0) with time zone null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "tool_runtime_sessions" add constraint "tool_runtime_sessions_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete cascade;

alter table "tool_runtime_sessions" add constraint "tool_runtime_sessions_role_assignment_id_foreign" foreign key ("role_assignment_id") references "role_assignments" ("id") on delete restrict;

alter table "tool_runtime_sessions" add constraint "tool_runtime_sessions_workspace_id_foreign" foreign key ("workspace_id") references "workspaces" ("id") on delete cascade;

alter table "tool_runtime_sessions" add constraint "tool_runtime_sessions_tool_id_foreign" foreign key ("tool_id") references "tools" ("id") on delete restrict;

alter table "tool_runtime_sessions" add constraint "tool_runtime_sessions_tool_version_id_foreign" foreign key ("tool_version_id") references "tool_versions" ("id") on delete restrict;

alter table "tool_runtime_sessions" add constraint "tool_runtime_sessions_work_session_id_foreign" foreign key ("work_session_id") references "assignment_work_sessions" ("id") on delete cascade;

alter table "tool_runtime_sessions" add primary key ("id");

create index "tool_runtime_sessions_login_session_id_index" on "tool_runtime_sessions" ("login_session_id");
