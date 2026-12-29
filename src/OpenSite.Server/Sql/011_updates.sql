-- Windows updates. The computers say what Windows Update offers them; that makes the list.
create table update_item (
    id int generated always as identity primary key,
    uid uuid not null unique,
    title text not null,
    kb text not null default '',
    kind text not null,
    severity text not null default '',
    size bigint not null default 0,
    released timestamptz not null,
    optional boolean not null default false,
    first_seen timestamptz not null default now(),
    decision text check (decision in ('Approved', 'Urgent', 'Declined')),   -- null: the rings decide by class and age
    decided_by text,
    decided_at timestamptz
);

create table update_ring (
    id int generated always as identity primary key,
    name text not null,
    description text not null default '',
    collection_id int not null references collection,
    position int not null,                                                  -- a device in several rings follows the lowest
    enabled boolean not null default true,
    kinds text[] not null,
    approved_only boolean not null default false,
    delay_days int not null check (delay_days between 0 and 365),
    deadline_days int not null check (deadline_days between 0 and 90),
    any_time boolean not null default false,
    restart boolean not null default true,
    quiet boolean not null default false,
    minutes int not null default 60 check (minutes between 15 and 720),
    control boolean not null default true,
    created_by text not null,
    created_at timestamptz not null default now()
);
create unique index update_ring_name on update_ring (lower(name));

create table device_update (
    device_id int not null references device on delete cascade,
    update_id int not null references update_item on delete cascade,
    state text not null,
    code int,
    message text not null default '',
    needed_since timestamptz not null default now(),
    changed_at timestamptz not null default now(),
    primary key (device_id, update_id)
);
create index device_update_item on device_update (update_id);

create table device_update_scan (
    device_id int primary key references device on delete cascade,
    scanned_at timestamptz,
    error text not null default '',
    reported_at timestamptz not null default now()
);

-- The ring that each device follows
create view device_ring as
    select distinct on (m.device_id) m.device_id, r.id as ring_id from update_ring r join collection_target m on m.collection_id = r.collection_id where r.enabled order by m.device_id, r.position, r.id;
