create table directory (
    id int generated always as identity primary key,
    dns_name text not null,
    netbios_name text not null,
    base_dn text not null,
    server text not null,
    port int not null,
    security text not null check (security in ('ldaps', 'starttls')),
    fingerprint text not null default '',
    bind_user text not null,
    bind_password bytea not null,
    find_computers boolean not null default true,
    find_users boolean not null default true,
    sign_in boolean not null default false,
    sync_minutes int not null default 60,
    last_attempt timestamptz,
    last_success timestamptz,
    last_error text not null default ''
);
create unique index directory_dns_name on directory (lower(dns_name));

create table device (
    id int generated always as identity primary key,
    uid uuid not null unique default gen_random_uuid(),
    name text not null,
    domain text not null default '',
    hardware_id text,
    serial_number text not null default '',
    architecture text not null default '',
    key_hash bytea unique,                 -- set once an agent has enrolled
    agent_version text not null default '',
    blocked boolean not null default false,
    enrolled_at timestamptz,
    last_seen timestamptz,
    last_inventory timestamptz,
    user_name text not null default '',
    addresses text[] not null default '{}',
    os_name text not null default '',
    os_version text not null default '',
    manufacturer text not null default '',
    model text not null default '',
    directory_id int references directory on delete set null,
    ad_guid uuid unique,
    created_at timestamptz not null default now()
);
create index device_name on device (lower(name));
create index device_hardware on device (hardware_id) where hardware_id is not null;

create table device_inventory (
    device_id int not null references device on delete cascade,
    class text not null,
    data jsonb not null
);
create index device_inventory_device on device_inventory (device_id, class);
create index device_inventory_class on device_inventory (class);

create table device_action (
    id bigint generated always as identity primary key,
    device_id int not null references device on delete cascade,
    type text not null,
    requested_by text not null,
    requested_at timestamptz not null default now(),
    delivered_at timestamptz,
    completed_at timestamptz
);
create unique index device_action_pending on device_action (device_id, type) where completed_at is null;

create table enrollment_token (
    id int generated always as identity primary key,
    name text not null,
    token_hash bytea not null unique,
    created_by text not null,
    created_at timestamptz not null default now(),
    expires_at timestamptz not null,
    max_uses int,
    uses int not null default 0,
    allow_replace boolean not null default false
);

create table client_settings (
    id int primary key default 1 check (id = 1),
    check_in_minutes int not null default 15,
    inventory_hours int not null default 24
);
insert into client_settings default values;

create table collection (
    id int generated always as identity primary key,
    name text not null,
    description text not null default '',
    limiting_id int references collection on delete restrict,
    built_in boolean not null default false,
    created_at timestamptz not null default now(),
    evaluated_at timestamptz,
    changed_at timestamptz,
    last_error text not null default '',
    check (built_in or limiting_id is not null)
);
create unique index collection_name on collection (lower(name));
create table collection_rule (
    id int generated always as identity primary key,
    collection_id int not null references collection on delete cascade,
    kind text not null check (kind in ('direct', 'query', 'include', 'exclude')),
    name text not null default '',
    device_id int references device on delete cascade,
    other_id int references collection on delete restrict,
    query jsonb,
    check ((kind = 'direct') = (device_id is not null) and (kind in ('include', 'exclude')) = (other_id is not null) and (kind = 'query') = (query is not null))
);
create index collection_rule_collection on collection_rule (collection_id);
create table collection_member (
    collection_id int not null references collection on delete cascade,
    device_id int not null references device on delete cascade,
    added_at timestamptz not null default now(),
    primary key (collection_id, device_id)
);
create index collection_member_device on collection_member (device_id);
insert into collection (name, description, built_in) values ('All Systems', 'Every device known to this site.', true);

create table directory_user (
    id int generated always as identity primary key,
    directory_id int not null references directory on delete cascade,
    ad_guid uuid not null unique,
    user_name text not null,
    display_name text not null default '',
    mail text not null default '',
    department text not null default '',
    title text not null default '',
    ou text not null default '',
    enabled boolean not null,
    groups text[] not null default '{}'
);

alter table admin_user alter column password_hash drop not null;
alter table admin_user add column directory_id int references directory on delete restrict;
alter table admin_user add column ad_guid uuid unique;
alter table admin_user add check ((directory_id is null) = (ad_guid is null) and (directory_id is null) = (password_hash is not null));

-- "10.0.26100" as {10,0,26100}, so versions compare as numbers. Trailing zero parts are ignored: 1.0 equals 1.0.0.
create function version_key(v text) returns numeric[] language sql immutable parallel safe as $$
    select coalesce(array_agg(coalesce(nullif(regexp_replace(left(p, 30), '\D', '', 'g'), ''), '0')::numeric order by n), '{}')
    from unnest(string_to_array(regexp_replace(trim(v), '([.](0+))+$', ''), '.')) with ordinality as t(p, n)
$$;
