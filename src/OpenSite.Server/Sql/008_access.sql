-- Desktop consoles that sign in with their own key
create table console (
    id int generated always as identity primary key,
    public_key bytea not null unique,
    name text not null,                          -- as the console reports it
    approved boolean not null default false,
    first_user text not null,
    last_user text not null,
    last_ip text not null default '',
    created_at timestamptz not null default now(),
    last_seen timestamptz not null default now(),
    approved_by text not null default '',
    approved_at timestamptz
);
alter table session add column console_id int references console on delete cascade;
alter table site add column approved_consoles_only boolean not null default false;
alter table site add column console_networks text[] not null default '{}';   -- empty: from anywhere

-- Active Directory groups whose members may sign in
create table admin_group (
    id int generated always as identity primary key,
    directory_id int not null references directory on delete restrict,
    ad_guid uuid not null unique,
    name text not null,                          -- DOMAIN\group
    created_at timestamptz not null default now()
);
create table admin_group_role (
    group_id int not null references admin_group on delete cascade,
    role_id int not null references security_role on delete restrict,
    primary key (group_id, role_id)
);
create table admin_group_scope (
    group_id int not null references admin_group on delete cascade,
    collection_id int not null references collection on delete restrict,
    primary key (group_id, collection_id)
);
create index admin_group_scope_collection on admin_group_scope (collection_id);
-- People who get their access from a group have an account of their own for sessions and the audit log, but no roles of their own
alter table admin_user add column from_group boolean not null default false;
alter table admin_user add column groups_checked timestamptz;
alter table admin_user add constraint admin_user_from_group check (not from_group or directory_id is not null);
create table admin_user_group (
    user_id int not null references admin_user on delete cascade,
    group_id int not null references admin_group on delete cascade,
    primary key (user_id, group_id)
);
create index admin_user_group_group on admin_user_group (group_id);
