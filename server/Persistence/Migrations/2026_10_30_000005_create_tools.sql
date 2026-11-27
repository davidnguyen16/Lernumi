create table "tools" ("id" uuid not null, "code" varchar(64) not null, "name" varchar(200) not null, "description" text null, "code_base_location" varchar(2048) null, "active_version_id" uuid null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "tools" add primary key ("id");

alter table "tools" add constraint "tools_code_unique" unique ("code");

create table "tool_versions" ("id" uuid not null, "tool_id" uuid not null, "created_by_id" uuid not null, "version" varchar(100) not null, "entry_path" varchar(512) not null, "manifest" jsonb not null, "archive_key" varchar(255) not null, "storage_prefix" varchar(255) not null, "sha256" char(64) not null, "compressed_size" integer not null, "unpacked_size" integer not null, "file_count" integer not null, "release_notes" text null, "created_at" timestamp(0) with time zone not null);

alter table "tool_versions" add constraint "tool_versions_tool_id_foreign" foreign key ("tool_id") references "tools" ("id") on delete restrict;

alter table "tool_versions" add constraint "tool_versions_created_by_id_foreign" foreign key ("created_by_id") references "users" ("id") on delete restrict;

alter table "tool_versions" add constraint "tool_versions_tool_id_version_unique" unique ("tool_id", "version");

alter table "tool_versions" add constraint "tool_versions_id_tool_id_unique" unique ("id", "tool_id");

alter table "tool_versions" add primary key ("id");

alter table "tool_versions" add constraint "tool_versions_archive_key_unique" unique ("archive_key");

alter table "tool_versions" add constraint "tool_versions_storage_prefix_unique" unique ("storage_prefix");

alter table "tools" add constraint "tools_active_version_id_foreign" foreign key ("active_version_id") references "tool_versions" ("id") on delete set null;
