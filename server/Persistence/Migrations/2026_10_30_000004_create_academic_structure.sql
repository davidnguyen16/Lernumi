alter table "institutions" alter column "website" type varchar(2048), alter column "website" drop not null, alter column "website" drop default, alter column "website" drop identity if exists;

alter table "institutions" add column "logo_key" varchar(2048) null;

comment on column "institutions"."website" is NULL;

alter table "subjects" add constraint "subjects_id_institution_id_unique" unique ("id", "institution_id");

create table "study_terms" ("id" uuid not null, "institution_id" uuid not null, "year" smallint not null, "session" smallint not null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "study_terms" add constraint "study_terms_institution_id_foreign" foreign key ("institution_id") references "institutions" ("id") on delete cascade;

alter table "study_terms" add constraint "study_terms_institution_id_year_session_unique" unique ("institution_id", "year", "session");

alter table "study_terms" add constraint "study_terms_id_institution_id_unique" unique ("id", "institution_id");

alter table "study_terms" add primary key ("id");

ALTER TABLE study_terms ADD CONSTRAINT study_term_number_range CHECK (year BETWEEN 1000 AND 9999 AND session BETWEEN 1 AND 99);

create table "study_term_periods" ("id" uuid not null, "study_term_id" uuid not null, "name" varchar(120) not null, "type" varchar(20) not null, "start_at" timestamp(0) with time zone not null, "end_at" timestamp(0) with time zone not null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "study_term_periods" add constraint "study_term_periods_study_term_id_foreign" foreign key ("study_term_id") references "study_terms" ("id") on delete cascade;

create index "study_term_periods_study_term_id_start_at_index" on "study_term_periods" ("study_term_id", "start_at");

alter table "study_term_periods" add primary key ("id");

ALTER TABLE study_term_periods ADD CONSTRAINT study_term_period_values CHECK (length(btrim(name)) > 0 AND type IN ('TEACHING','BREAK','EXAM') AND end_at > start_at);

create table "offerings" ("id" uuid not null, "institution_id" uuid not null, "subject_id" uuid not null, "term_id" uuid not null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "offerings" add constraint "offerings_institution_id_foreign" foreign key ("institution_id") references "institutions" ("id") on delete restrict;

alter table "offerings" add constraint "offerings_subject_id_institution_id_foreign" foreign key ("subject_id", "institution_id") references "subjects" ("id", "institution_id") on delete restrict;

alter table "offerings" add constraint "offerings_term_id_institution_id_foreign" foreign key ("term_id", "institution_id") references "study_terms" ("id", "institution_id") on delete restrict;

alter table "offerings" add constraint "offerings_subject_id_term_id_unique" unique ("subject_id", "term_id");

create index "offerings_term_id_index" on "offerings" ("term_id");

alter table "offerings" add primary key ("id");
