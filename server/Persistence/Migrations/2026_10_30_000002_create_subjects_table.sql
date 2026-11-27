create table "subjects" ("id" uuid not null, "institution_id" uuid not null, "subject_code" varchar(20) not null, "subject_name" varchar(200) not null, "subject_description" varchar(1000) null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "subjects" add constraint "subjects_institution_id_foreign" foreign key ("institution_id") references "institutions" ("id") on delete cascade;

alter table "subjects" add constraint "subjects_institution_id_subject_code_unique" unique ("institution_id", "subject_code");

alter table "subjects" add primary key ("id");

ALTER TABLE subjects
ADD CONSTRAINT subjects_code_format_check
CHECK (subject_code ~ '^[A-Z0-9-]{2,20}$'),
ADD CONSTRAINT subjects_name_not_blank_check
CHECK (length(btrim(subject_name)) > 0);
