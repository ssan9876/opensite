create table site (
    id int primary key default 1 check (id = 1),
    code text not null check (code ~ '^[A-Z0-9]{3}$'),
    name text not null,
    created_at timestamptz not null default now()
);
create table site_system (
    id int generated always as identity primary key,
    host_name text not null,
    platform text not null,
    version text not null,
    created_at timestamptz not null default now(),
    last_seen timestamptz not null default now()
);
create unique index site_system_host on site_system (lower(host_name));
create table site_system_role (
    system_id int not null references site_system on delete cascade,
    role text not null,
    primary key (system_id, role)
);
create table security_role (
    id int generated always as identity primary key,
    name text not null,
    description text not null default '',
    built_in boolean not null default false,
    permissions text[] not null
);
create unique index security_role_name on security_role (lower(name));
create table admin_user (
    id int generated always as identity primary key,
    user_name text not null,
    display_name text not null default '',
    password_hash text not null,
    enabled boolean not null default true,
    must_change_password boolean not null default false,
    failed_count int not null default 0,
    locked_until timestamptz,
    created_at timestamptz not null default now(),
    last_login timestamptz
);
create unique index admin_user_name on admin_user (lower(user_name));
create table admin_user_role (
    user_id int not null references admin_user on delete cascade,
    role_id int not null references security_role on delete restrict,
    primary key (user_id, role_id)
);
create table session (
    token_hash bytea primary key,
    user_id int not null references admin_user on delete cascade,
    created_at timestamptz not null default now(),
    last_seen timestamptz not null default now(),
    expires_at timestamptz not null
);
create table audit_log (
    id bigint generated always as identity primary key,
    at timestamptz not null default now(),
    user_name text not null,
    action text not null,
    object_type text not null default '',
    object_name text not null default '',
    success boolean not null default true,
    client_ip text not null default '',
    detail text not null default ''
);
create table status_message (
    id bigint generated always as identity primary key,
    at timestamptz not null default now(),
    severity text not null check (severity in ('Information', 'Warning', 'Error')),
    component text not null,
    host_name text not null,
    message text not null
);
create index status_message_at on status_message (at desc);
