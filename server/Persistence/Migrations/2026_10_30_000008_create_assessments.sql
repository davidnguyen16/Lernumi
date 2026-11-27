create table "assessments" ("id" uuid not null, "offering_id" uuid not null, "name" varchar(200) not null, "description" text null, "weight" decimal(5, 2) not null, "hurdle" boolean not null default '0', "is_group" boolean not null default '0', "publish_at" timestamp(0) with time zone null, "due_at" timestamp(0) with time zone null, "expected_due" varchar(500) null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "assessments" add constraint "assessments_offering_id_foreign" foreign key ("offering_id") references "offerings" ("id") on delete restrict;

create index "assessments_offering_id_publish_at_index" on "assessments" ("offering_id", "publish_at");

alter table "assessments" add primary key ("id");

ALTER TABLE assessments ADD CONSTRAINT assessment_values CHECK (length(btrim(name)) > 0 AND weight >= 0 AND weight <= 100 AND (due_at IS NULL OR publish_at IS NULL OR due_at >= publish_at));

create table "assessment_allow_tools" ("assessment_id" uuid not null, "tool_id" uuid not null);

alter table "assessment_allow_tools" add constraint "assessment_allow_tools_assessment_id_foreign" foreign key ("assessment_id") references "assessments" ("id") on delete cascade;

alter table "assessment_allow_tools" add constraint "assessment_allow_tools_tool_id_foreign" foreign key ("tool_id") references "tools" ("id") on delete restrict;

alter table "assessment_allow_tools" add primary key ("assessment_id", "tool_id");
