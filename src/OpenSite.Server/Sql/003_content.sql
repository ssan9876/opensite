-- Folders on the site server that packages may be read from, besides the built-in "source" folder
create table content_settings (
    id int primary key default 1 check (id = 1),
    source_roots text[] not null default '{}'
);
insert into content_settings default values;

create table package (
    id int generated always as identity primary key,
    name text not null,
    manufacturer text not null default '',
    version text not null default '',
    description text not null default '',
    source text not null,
    state text not null default 'Pending' check (state in ('Pending', 'Processing', 'Ready', 'Failed')),
    error text not null default '',
    read_bytes bigint not null default 0,
    check_store boolean not null default false,
    content_id int,
    created_by text not null,
    created_at timestamptz not null default now()
);
create unique index package_name on package (lower(name), lower(version));
create table content (
    id int generated always as identity primary key,
    package_id int not null references package on delete cascade,
    number int not null,
    manifest text not null check (manifest ~ '^[0-9a-f]{64}$'),
    size bigint not null,
    files int not null,
    new_bytes bigint not null,
    created_at timestamptz not null default now(),
    unique (package_id, number)
);
create index content_manifest on content (manifest);
alter table package add foreign key (content_id) references content on delete set null;

create table distribution_point (
    id int generated always as identity primary key,
    uid uuid not null unique default gen_random_uuid(),
    system_id int not null unique references site_system on delete cascade,
    built_in boolean not null default false,        -- the site server handing out its own content library
    port int not null check (port between 1 and 65535),
    key_hash bytea unique,                          -- set once the distribution point has joined
    token_hash bytea unique,
    token_expires timestamptz,
    limit_mbps int check (limit_mbps > 0),
    hours_start int check (hours_start between 0 and 23),
    hours_end int check (hours_end between 0 and 23),
    validate_days int not null default 30 check (validate_days between 1 and 365),
    free_bytes bigint not null default 0,
    total_bytes bigint not null default 0,
    last_seen timestamptz,
    check ((hours_start is null) = (hours_end is null))
);
create unique index distribution_point_built_in on distribution_point (built_in) where built_in;
create table dp_group (
    id int generated always as identity primary key,
    name text not null,
    description text not null default ''
);
create unique index dp_group_name on dp_group (lower(name));
create table dp_group_member (
    group_id int not null references dp_group on delete cascade,
    dp_id int not null references distribution_point on delete cascade,
    primary key (group_id, dp_id)
);
create index dp_group_member_dp on dp_group_member (dp_id);

-- What was distributed where. A distribution point that joins a group later gets the group's content too.
create table package_dp (
    package_id int not null references package on delete cascade,
    dp_id int not null references distribution_point on delete cascade,
    primary key (package_id, dp_id)
);
create table package_dp_group (
    package_id int not null references package on delete cascade,
    group_id int not null references dp_group on delete cascade,
    primary key (package_id, group_id)
);
create view package_target as
    select package_id, dp_id from package_dp
    union select g.package_id, m.dp_id from package_dp_group g join dp_group_member m on m.group_id = g.group_id;

-- What distribution points report, and requests to check their copy
create table dp_content (
    dp_id int not null references distribution_point on delete cascade,
    package_id int not null references package on delete cascade,
    manifest text not null default '',
    state text not null default 'Waiting',
    done_bytes bigint not null default 0,
    message text not null default '',
    changed_at timestamptz not null default now(),
    validated_at timestamptz,
    validate_no int not null default 0,
    validate_done int not null default 0,
    primary key (dp_id, package_id)
);
create view package_status as
    select t.package_id, t.dp_id, c.size, s.validated_at, s.changed_at,
        case when d.built_in then case when p.content_id is null then 'Waiting' when p.check_store then 'Validating' else 'Complete' end
            when s.manifest is distinct from c.manifest then 'Waiting' when s.state = 'Complete' and s.validate_done < s.validate_no then 'Validating' else s.state end as state,
        case when d.built_in then coalesce(c.size, 0) when s.manifest is distinct from c.manifest then 0 else s.done_bytes end as done_bytes,
        case when c.id is null then 'The package has no content yet.' when d.built_in then '' when d.key_hash is null then 'The distribution point has not joined the site yet.'
            when s.manifest is distinct from c.manifest then '' else s.message end as message
    from package_target t join package p on p.id = t.package_id join distribution_point d on d.id = t.dp_id
        left join content c on c.id = p.content_id left join dp_content s on s.dp_id = t.dp_id and s.package_id = t.package_id;

create table boundary_group (
    id int generated always as identity primary key,
    name text not null,
    description text not null default '',
    built_in boolean not null default false,        -- used for clients that are in no other group
    use_default boolean not null default true       -- its clients may also use the default group
);
create unique index boundary_group_name on boundary_group (lower(name));
create unique index boundary_group_built_in on boundary_group (built_in) where built_in;
insert into boundary_group (name, description, built_in) values ('Default Boundary Group', 'Used by computers that are in no other boundary group.', true);
create table boundary (
    id int generated always as identity primary key,
    group_id int not null references boundary_group on delete cascade,
    kind text not null check (kind in ('range', 'site')),
    value text not null,
    first inet,
    last inet,
    check ((kind = 'range') = (first is not null) and (first is null) = (last is null))
);
create index boundary_group_id on boundary (group_id);
create table boundary_group_dp (
    group_id int not null references boundary_group on delete cascade,
    dp_id int not null references distribution_point on delete cascade,
    primary key (group_id, dp_id)
);
alter table device add column ad_site text not null default '';

create table remote_install (
    id int generated always as identity primary key,
    kind text not null check (kind in ('Distribution point', 'Agent')),
    host text not null,
    dp_id int references distribution_point on delete cascade,
    state text not null default 'Running' check (state in ('Running', 'Succeeded', 'Failed')),
    log text not null default '',
    created_by text not null,
    created_at timestamptz not null default now(),
    finished_at timestamptz
);
