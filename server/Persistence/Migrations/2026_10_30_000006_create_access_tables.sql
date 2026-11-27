create table "permissions" ("code" varchar(100) not null, "description" varchar(255) not null);

alter table "permissions" add primary key ("code");

insert into "permissions" ("code", "description") values ('institution.view', 'Institution view.');

insert into "permissions" ("code", "description") values ('institution.settings.view', 'Institution settings view.');

insert into "permissions" ("code", "description") values ('institution.settings.update', 'Institution settings update.');

insert into "permissions" ("code", "description") values ('offering.create', 'Offering create.');

insert into "permissions" ("code", "description") values ('member.view', 'Member view.');

insert into "permissions" ("code", "description") values ('audit.view', 'Audit view.');

insert into "permissions" ("code", "description") values ('assessment.view_published', 'Assessment view published.');

insert into "permissions" ("code", "description") values ('assessment.attempt', 'Assessment attempt.');

insert into "permissions" ("code", "description") values ('attempt.start', 'Attempt start.');

insert into "permissions" ("code", "description") values ('attempt.submit', 'Attempt submit.');

insert into "permissions" ("code", "description") values ('attempt.view_own', 'Attempt view own.');

insert into "permissions" ("code", "description") values ('attempt.view_all', 'Attempt view all.');

insert into "permissions" ("code", "description") values ('attempt.mark', 'Attempt mark.');

insert into "permissions" ("code", "description") values ('attempt.replay', 'Attempt replay.');

insert into "permissions" ("code", "description") values ('attempt.result.finalize', 'Attempt result finalize.');

insert into "permissions" ("code", "description") values ('tool.launch', 'Tool launch.');

insert into "permissions" ("code", "description") values ('tool_session.replay_own', 'Tool session replay own.');

insert into "permissions" ("code", "description") values ('tool_session.replay_all', 'Tool session replay all.');

insert into "permissions" ("code", "description") values ('institution.settings.manage', 'Institution settings manage.');

insert into "permissions" ("code", "description") values ('subject.manage', 'Subject manage.');

insert into "permissions" ("code", "description") values ('term.manage', 'Term manage.');

insert into "permissions" ("code", "description") values ('role.manage', 'Role manage.');

insert into "permissions" ("code", "description") values ('role_request.review', 'Role request review.');

insert into "permissions" ("code", "description") values ('scope_request.review', 'Scope request review.');

insert into "permissions" ("code", "description") values ('role_assignment.manage', 'Role assignment manage.');

insert into "permissions" ("code", "description") values ('scope_assignment.manage', 'Scope assignment manage.');

insert into "permissions" ("code", "description") values ('scope_assignment_code.manage', 'Scope assignment code manage.');

insert into "permissions" ("code", "description") values ('offering.manage', 'Offering manage.');

insert into "permissions" ("code", "description") values ('assessment.manage', 'Assessment manage.');

insert into "permissions" ("code", "description") values ('subject.create', 'Subject create.');

insert into "permissions" ("code", "description") values ('subject.view', 'Subject view.');

insert into "permissions" ("code", "description") values ('subject.update', 'Subject update.');

insert into "permissions" ("code", "description") values ('subject.delete', 'Subject delete.');

insert into "permissions" ("code", "description") values ('term.create', 'Term create.');

insert into "permissions" ("code", "description") values ('term.view', 'Term view.');

insert into "permissions" ("code", "description") values ('term.update', 'Term update.');

insert into "permissions" ("code", "description") values ('term.delete', 'Term delete.');

insert into "permissions" ("code", "description") values ('role.create', 'Role create.');

insert into "permissions" ("code", "description") values ('role.view', 'Role view.');

insert into "permissions" ("code", "description") values ('role.update', 'Role update.');

insert into "permissions" ("code", "description") values ('role.delete', 'Role delete.');

insert into "permissions" ("code", "description") values ('role_request.view', 'Role request view.');

insert into "permissions" ("code", "description") values ('role_request.approve', 'Role request approve.');

insert into "permissions" ("code", "description") values ('role_request.reject', 'Role request reject.');

insert into "permissions" ("code", "description") values ('scope_request.view', 'Scope request view.');

insert into "permissions" ("code", "description") values ('scope_request.approve', 'Scope request approve.');

insert into "permissions" ("code", "description") values ('scope_request.reject', 'Scope request reject.');

insert into "permissions" ("code", "description") values ('role_assignment.view', 'Role assignment view.');

insert into "permissions" ("code", "description") values ('role_assignment.create', 'Role assignment create.');

insert into "permissions" ("code", "description") values ('role_assignment.revoke', 'Role assignment revoke.');

insert into "permissions" ("code", "description") values ('scope_assignment.view', 'Scope assignment view.');

insert into "permissions" ("code", "description") values ('scope_assignment.create', 'Scope assignment create.');

insert into "permissions" ("code", "description") values ('scope_assignment.revoke', 'Scope assignment revoke.');

insert into "permissions" ("code", "description") values ('scope_assignment_code.view', 'Scope assignment code view.');

insert into "permissions" ("code", "description") values ('scope_assignment_code.create', 'Scope assignment code create.');

insert into "permissions" ("code", "description") values ('scope_assignment_code.revoke', 'Scope assignment code revoke.');

insert into "permissions" ("code", "description") values ('offering.view', 'Offering view.');

insert into "permissions" ("code", "description") values ('offering.update', 'Offering update.');

insert into "permissions" ("code", "description") values ('offering.delete', 'Offering delete.');

insert into "permissions" ("code", "description") values ('assessment.create', 'Assessment create.');

insert into "permissions" ("code", "description") values ('assessment.view', 'Assessment view.');

insert into "permissions" ("code", "description") values ('assessment.update', 'Assessment update.');

insert into "permissions" ("code", "description") values ('assessment.delete', 'Assessment delete.');

create table "roles" ("id" uuid not null, "institution_id" uuid not null, "role_code" varchar(100) not null, "role_name" varchar(200) not null, "scope_type" varchar(20) not null, "request_mode" varchar(20) not null default 'DISABLED', "auto_grant_email_regex" varchar(500) null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "roles" add constraint "roles_institution_id_foreign" foreign key ("institution_id") references "institutions" ("id") on delete restrict;

alter table "roles" add constraint "roles_institution_id_role_code_unique" unique ("institution_id", "role_code");

alter table "roles" add primary key ("id");

ALTER TABLE roles ADD CONSTRAINT roles_scope_type_check CHECK (scope_type IN ('INSTITUTION','OFFERING') AND request_mode IN ('DISABLED','PUBLIC','CONDITIONAL'));

create table "role_permissions" ("role_id" uuid not null, "permission_code" varchar(100) not null);

alter table "role_permissions" add constraint "role_permissions_role_id_foreign" foreign key ("role_id") references "roles" ("id") on delete cascade;

alter table "role_permissions" add constraint "role_permissions_permission_code_foreign" foreign key ("permission_code") references "permissions" ("code") on delete restrict;

alter table "role_permissions" add primary key ("role_id", "permission_code");

create table "role_inclusions" ("including_role_id" uuid not null, "included_role_id" uuid not null);

alter table "role_inclusions" add constraint "role_inclusions_including_role_id_foreign" foreign key ("including_role_id") references "roles" ("id") on delete cascade;

alter table "role_inclusions" add constraint "role_inclusions_included_role_id_foreign" foreign key ("included_role_id") references "roles" ("id") on delete restrict;

alter table "role_inclusions" add primary key ("including_role_id", "included_role_id");

create table "role_request_visibilities" ("requestable_role_id" uuid not null, "required_role_id" uuid not null);

alter table "role_request_visibilities" add constraint "role_request_visibilities_requestable_role_id_foreign" foreign key ("requestable_role_id") references "roles" ("id") on delete cascade;

alter table "role_request_visibilities" add constraint "role_request_visibilities_required_role_id_foreign" foreign key ("required_role_id") references "roles" ("id") on delete restrict;

alter table "role_request_visibilities" add primary key ("requestable_role_id", "required_role_id");

create table "role_assignments" ("id" uuid not null, "user_id" uuid not null, "role_id" uuid not null, "granted_by_id" uuid null, "granted_at" timestamp(0) with time zone not null default CURRENT_TIMESTAMP, "revoked_at" timestamp(0) with time zone null, "revoked_by_id" uuid null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "role_assignments" add constraint "role_assignments_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete restrict;

alter table "role_assignments" add constraint "role_assignments_role_id_foreign" foreign key ("role_id") references "roles" ("id") on delete restrict;

alter table "role_assignments" add constraint "role_assignments_granted_by_id_foreign" foreign key ("granted_by_id") references "users" ("id") on delete restrict;

alter table "role_assignments" add constraint "role_assignments_revoked_by_id_foreign" foreign key ("revoked_by_id") references "users" ("id") on delete restrict;

alter table "role_assignments" add primary key ("id");

CREATE UNIQUE INDEX role_assignments_active_unique ON role_assignments (user_id, role_id) WHERE revoked_at IS NULL;

create table "scope_assignment_codes" ("id" uuid not null, "offering_id" uuid not null, "created_by_id" uuid not null, "code_hash" varchar(64) not null, "expires_at" timestamp(0) with time zone null, "used_at" timestamp(0) with time zone null, "revoked_at" timestamp(0) with time zone null, "revoked_by_id" uuid null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "scope_assignment_codes" add constraint "scope_assignment_codes_offering_id_foreign" foreign key ("offering_id") references "offerings" ("id") on delete restrict;

alter table "scope_assignment_codes" add constraint "scope_assignment_codes_created_by_id_foreign" foreign key ("created_by_id") references "users" ("id") on delete restrict;

alter table "scope_assignment_codes" add constraint "scope_assignment_codes_revoked_by_id_foreign" foreign key ("revoked_by_id") references "users" ("id") on delete restrict;

alter table "scope_assignment_codes" add primary key ("id");

alter table "scope_assignment_codes" add constraint "scope_assignment_codes_code_hash_unique" unique ("code_hash");

create table "scope_assignments" ("id" uuid not null, "role_assignment_id" uuid not null, "offering_id" uuid not null, "granted_by_id" uuid null, "scope_assignment_code_id" uuid null, "granted_at" timestamp(0) with time zone not null default CURRENT_TIMESTAMP, "revoked_at" timestamp(0) with time zone null, "revoked_by_id" uuid null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "scope_assignments" add constraint "scope_assignments_role_assignment_id_foreign" foreign key ("role_assignment_id") references "role_assignments" ("id") on delete restrict;

alter table "scope_assignments" add constraint "scope_assignments_offering_id_foreign" foreign key ("offering_id") references "offerings" ("id") on delete restrict;

alter table "scope_assignments" add constraint "scope_assignments_granted_by_id_foreign" foreign key ("granted_by_id") references "users" ("id") on delete restrict;

alter table "scope_assignments" add constraint "scope_assignments_scope_assignment_code_id_foreign" foreign key ("scope_assignment_code_id") references "scope_assignment_codes" ("id") on delete restrict;

alter table "scope_assignments" add constraint "scope_assignments_revoked_by_id_foreign" foreign key ("revoked_by_id") references "users" ("id") on delete restrict;

alter table "scope_assignments" add primary key ("id");

alter table "scope_assignments" add constraint "scope_assignments_scope_assignment_code_id_unique" unique ("scope_assignment_code_id");

CREATE UNIQUE INDEX scope_assignments_active_unique ON scope_assignments (role_assignment_id, offering_id) WHERE revoked_at IS NULL;

create table "role_requests" ("id" uuid not null, "user_id" uuid not null, "institution_id" uuid not null, "role_id" uuid not null, "status" varchar(20) not null default 'PENDING', "note" text null, "requested_at" timestamp(0) with time zone not null default CURRENT_TIMESTAMP, "processed_at" timestamp(0) with time zone null, "processed_by_id" uuid null, "approved_assignment_id" uuid null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "role_requests" add constraint "role_requests_user_id_foreign" foreign key ("user_id") references "users" ("id") on delete restrict;

alter table "role_requests" add constraint "role_requests_institution_id_foreign" foreign key ("institution_id") references "institutions" ("id") on delete restrict;

alter table "role_requests" add constraint "role_requests_role_id_foreign" foreign key ("role_id") references "roles" ("id") on delete restrict;

alter table "role_requests" add constraint "role_requests_processed_by_id_foreign" foreign key ("processed_by_id") references "users" ("id") on delete set null;

alter table "role_requests" add constraint "role_requests_approved_assignment_id_foreign" foreign key ("approved_assignment_id") references "role_assignments" ("id") on delete restrict;

alter table "role_requests" add primary key ("id");

alter table "role_requests" add constraint "role_requests_approved_assignment_id_unique" unique ("approved_assignment_id");

CREATE UNIQUE INDEX role_requests_pending_unique ON role_requests (user_id, role_id) WHERE status = 'PENDING';

create table "scope_assignment_requests" ("id" uuid not null, "role_assignment_id" uuid not null, "offering_id" uuid not null, "status" varchar(20) not null default 'PENDING', "note" text null, "requested_at" timestamp(0) with time zone not null default CURRENT_TIMESTAMP, "processed_at" timestamp(0) with time zone null, "processed_by_id" uuid null, "approved_scope_assignment_id" uuid null, "created_at" timestamp(0) with time zone null, "updated_at" timestamp(0) with time zone null);

alter table "scope_assignment_requests" add constraint "scope_assignment_requests_role_assignment_id_foreign" foreign key ("role_assignment_id") references "role_assignments" ("id") on delete restrict;

alter table "scope_assignment_requests" add constraint "scope_assignment_requests_offering_id_foreign" foreign key ("offering_id") references "offerings" ("id") on delete restrict;

alter table "scope_assignment_requests" add constraint "scope_assignment_requests_processed_by_id_foreign" foreign key ("processed_by_id") references "users" ("id") on delete set null;

alter table "scope_assignment_requests" add constraint "scope_assignment_requests_approved_scope_assignment_id_foreign" foreign key ("approved_scope_assignment_id") references "scope_assignments" ("id") on delete restrict;

alter table "scope_assignment_requests" add primary key ("id");

alter table "scope_assignment_requests" add constraint "scope_assignment_requests_approved_scope_assignment_id_unique" unique ("approved_scope_assignment_id");

CREATE UNIQUE INDEX scope_requests_pending_unique ON scope_assignment_requests (role_assignment_id, offering_id) WHERE status = 'PENDING';

ALTER TABLE role_requests ADD CONSTRAINT role_requests_status_check CHECK (status IN ('PENDING','APPROVED','REJECTED') AND ((status = 'PENDING' AND processed_at IS NULL) OR (status <> 'PENDING' AND processed_at IS NOT NULL)));

ALTER TABLE scope_assignment_requests ADD CONSTRAINT scope_assignment_requests_status_check CHECK (status IN ('PENDING','APPROVED','REJECTED') AND ((status = 'PENDING' AND processed_at IS NULL) OR (status <> 'PENDING' AND processed_at IS NOT NULL)));

create table "access_audit_logs" ("id" uuid not null, "institution_id" uuid null, "actor_id" uuid null, "action" varchar(100) not null, "subject_id" uuid null, "metadata" jsonb not null default '{}', "created_at" timestamp(0) with time zone not null default CURRENT_TIMESTAMP);

alter table "access_audit_logs" add constraint "access_audit_logs_institution_id_foreign" foreign key ("institution_id") references "institutions" ("id") on delete restrict;

alter table "access_audit_logs" add constraint "access_audit_logs_actor_id_foreign" foreign key ("actor_id") references "users" ("id") on delete set null;

create index "access_audit_logs_institution_id_created_at_index" on "access_audit_logs" ("institution_id", "created_at");

alter table "access_audit_logs" add primary key ("id");
