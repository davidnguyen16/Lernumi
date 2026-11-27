create table "users" ("id" uuid not null, "name" varchar(200) not null, "first_name" varchar(100) null, "last_name" varchar(100) null, "email" varchar(254) not null, "email_verified_at" timestamp(0) with time zone null, "password" varchar(255) not null, "is_admin" boolean not null default '0', "is_active" boolean not null default '1', "avatar_key" varchar(255) null, "remember_token" varchar(100) null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "users" add primary key ("id");

alter table "users" add constraint "users_email_unique" unique ("email");

create table "password_reset_tokens" ("email" varchar(255) not null, "token" varchar(255) not null, "created_at" timestamp(0) with time zone null);

alter table "password_reset_tokens" add primary key ("email");

create table "sessions" ("id" varchar(255) not null, "user_id" uuid null, "ip_address" varchar(45) null, "user_agent" text null, "payload" text not null, "last_activity" integer not null);

alter table "sessions" add constraint "sessions_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete cascade;

alter table "sessions" add primary key ("id");

create index "sessions_last_activity_index" on "sessions" ("last_activity");

create table "personal_access_tokens" ("id" bigserial not null primary key, "tokenable_type" varchar(255) not null, "tokenable_id" uuid not null, "name" varchar(255) not null, "token" varchar(64) not null, "abilities" text null, "last_used_at" timestamp(0) with time zone null, "expires_at" timestamp(0) with time zone null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

create index "personal_access_tokens_tokenable_type_tokenable_id_index" on "personal_access_tokens" ("tokenable_type", "tokenable_id");

alter table "personal_access_tokens" add constraint "personal_access_tokens_token_unique" unique ("token");

create index "personal_access_tokens_expires_at_index" on "personal_access_tokens" ("expires_at");
