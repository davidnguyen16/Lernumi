create table "institutions" ("id" uuid not null, "name" varchar(200) not null, "website" varchar(255) null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "institutions" add primary key ("id");
