create table "assessment_groups" ("id" uuid not null, "assessment_id" uuid not null, "name" varchar(120) not null, "created_by_id" uuid not null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "assessment_groups" add constraint "assessment_groups_assessment_id_foreign" foreign key ("assessment_id") references "assessments" ("id") on delete restrict;

alter table "assessment_groups" add constraint "assessment_groups_created_by_id_foreign" foreign key ("created_by_id") references "users" ("id") on delete restrict;

alter table "assessment_groups" add constraint "assessment_groups_id_assessment_id_unique" unique ("id", "assessment_id");

alter table "assessment_groups" add primary key ("id");

create table "assessment_group_members" ("id" uuid not null, "group_id" uuid not null, "assessment_id" uuid not null, "user_id" uuid not null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "assessment_group_members" add constraint "assessment_group_members_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete restrict;

alter table "assessment_group_members" add constraint "assessment_group_members_group_id_assessment_id_foreign" foreign key ("group_id", "assessment_id") references "assessment_groups" ("id", "assessment_id") on delete cascade;

alter table "assessment_group_members" add constraint "assessment_group_members_group_id_user_id_unique" unique ("group_id", "user_id");

alter table "assessment_group_members" add constraint "assessment_group_members_assessment_id_user_id_unique" unique ("assessment_id", "user_id");

alter table "assessment_group_members" add primary key ("id");

create table "assessment_attempts" ("id" uuid not null, "user_id" uuid not null, "assessment_id" uuid not null, "group_id" uuid null, "start_at" timestamp(0) with time zone not null default CURRENT_TIMESTAMP, "submit_at" timestamp(0) with time zone null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "assessment_attempts" add constraint "assessment_attempts_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete restrict;

alter table "assessment_attempts" add constraint "assessment_attempts_assessment_id_foreign" foreign key ("assessment_id") references "assessments" ("id") on delete restrict;

alter table "assessment_attempts" add constraint "assessment_attempts_group_id_assessment_id_foreign" foreign key ("group_id", "assessment_id") references "assessment_groups" ("id", "assessment_id") on delete restrict;

create index "assessment_attempts_assessment_id_user_id_start_at_index" on "assessment_attempts" ("assessment_id", "user_id", "start_at");

alter table "assessment_attempts" add primary key ("id");

create table "assessment_attempt_marks" ("id" uuid not null, "attempt_id" uuid not null, "marked_by_id" uuid not null, "score" decimal(10, 2) null, "out_of" decimal(10, 2) not null default '100', "feedback" text null, "status" varchar(20) not null default 'DRAFT', "supersedes_mark_id" uuid null, "submitted_at" timestamp(0) with time zone null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "assessment_attempt_marks" add constraint "assessment_attempt_marks_attempt_id_foreign" foreign key ("attempt_id") references "assessment_attempts" ("id") on delete restrict;

alter table "assessment_attempt_marks" add constraint "assessment_attempt_marks_marked_by_id_foreign" foreign key ("marked_by_id") references "users" ("id") on delete restrict;

alter table "assessment_attempt_marks" add constraint "assessment_attempt_marks_id_attempt_id_unique" unique ("id", "attempt_id");

alter table "assessment_attempt_marks" add constraint "assessment_attempt_marks_supersedes_mark_id_attempt_id_foreign" foreign key ("supersedes_mark_id", "attempt_id") references "assessment_attempt_marks" ("id", "attempt_id") on delete restrict;

alter table "assessment_attempt_marks" add primary key ("id");

ALTER TABLE assessment_attempt_marks ADD CONSTRAINT assessment_marks_values CHECK (out_of > 0 AND out_of <= 1000000 AND (score IS NULL OR (score >= 0 AND score <= out_of)) AND status IN ('DRAFT','SUBMITTED','SUPERSEDED') AND ((status = 'DRAFT' AND submitted_at IS NULL) OR (status <> 'DRAFT' AND score IS NOT NULL AND submitted_at IS NOT NULL)));

CREATE UNIQUE INDEX assessment_marks_one_draft ON assessment_attempt_marks (attempt_id, marked_by_id) WHERE status = 'DRAFT';

ALTER TABLE assessment_attempts ADD CONSTRAINT assessment_attempt_dates CHECK (submit_at IS NULL OR submit_at >= start_at);

create table "assessment_attempt_results" ("attempt_id" uuid not null, "mark_id" uuid not null, "finalised_by_id" uuid not null, "finalised_at" timestamp(0) with time zone not null, "note" text null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "assessment_attempt_results" add constraint "assessment_attempt_results_attempt_id_foreign" foreign key ("attempt_id") references "assessment_attempts" ("id") on delete restrict;

alter table "assessment_attempt_results" add constraint "assessment_attempt_results_mark_id_attempt_id_foreign" foreign key ("mark_id", "attempt_id") references "assessment_attempt_marks" ("id", "attempt_id") on delete restrict;

alter table "assessment_attempt_results" add constraint "assessment_attempt_results_finalised_by_id_foreign" foreign key ("finalised_by_id") references "users" ("id") on delete restrict;

alter table "assessment_attempt_results" add primary key ("attempt_id");

create table "assessment_plans" ("id" uuid not null, "user_id" uuid not null, "assessment_id" uuid not null, "start_date" date not null, "end_date" date not null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "assessment_plans" add constraint "assessment_plans_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete cascade;

alter table "assessment_plans" add constraint "assessment_plans_assessment_id_foreign" foreign key ("assessment_id") references "assessments" ("id") on delete cascade;

alter table "assessment_plans" add constraint "assessment_plans_user_id_assessment_id_unique" unique ("user_id", "assessment_id");

alter table "assessment_plans" add primary key ("id");

ALTER TABLE assessment_plans ADD CONSTRAINT assessment_plan_dates CHECK (end_date >= start_date);

create table "calendar_events" ("id" uuid not null, "user_id" uuid not null, "offering_id" uuid null, "title" varchar(120) not null, "note" text null, "start_at" timestamp(0) with time zone not null, "end_at" timestamp(0) with time zone not null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "calendar_events" add constraint "calendar_events_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete cascade;

alter table "calendar_events" add constraint "calendar_events_offering_id_foreign" foreign key ("offering_id") references "offerings" ("id") on delete set null;

create index "calendar_events_user_id_start_at_index" on "calendar_events" ("user_id", "start_at");

alter table "calendar_events" add primary key ("id");

ALTER TABLE calendar_events ADD CONSTRAINT calendar_event_dates CHECK (end_at > start_at AND end_at - start_at <= interval '24 hours');
