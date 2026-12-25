create table application (
    id int generated always as identity primary key,
    name text not null,
    publisher text not null default '',
    version text not null default '',
    description text not null default '',
    revision int not null default 1,
    created_by text not null,
    created_at timestamptz not null default now(),
    changed_at timestamptz not null default now()
);
create unique index application_name on application (lower(name), lower(version));
create table app_type (
    id int generated always as identity primary key,
    app_id int not null references application on delete cascade,
    position int not null,
    name text not null,
    settings jsonb not null
);
create index app_type_app on app_type (app_id);
create table app_dependency (
    app_id int not null references application on delete cascade,
    needs_id int not null references application on delete restrict,
    primary key (app_id, needs_id), check (app_id <> needs_id)
);
create index app_dependency_needs on app_dependency (needs_id);
create table app_supersede (
    app_id int not null references application on delete cascade,
    old_id int not null references application on delete restrict,
    uninstall boolean not null default false,
    primary key (app_id, old_id), check (app_id <> old_id)
);
create index app_supersede_old on app_supersede (old_id);

-- The files of a deployment type are a package that belongs to it, so they are distributed and checked in the same way
alter table package add column app_type_id int unique references app_type on delete cascade;
drop index package_name;
create unique index package_name on package (lower(name), lower(version)) where app_type_id is null;
create table package_program (
    id int generated always as identity primary key,
    package_id int not null references package on delete cascade,
    name text not null,
    command text not null,
    timeout_minutes int not null default 60 check (timeout_minutes between 1 and 720),
    success_codes int[] not null default '{0}',
    restart_codes int[] not null default '{3010,1641}'
);
create unique index package_program_name on package_program (package_id, lower(name));

create table deployment (
    id int generated always as identity primary key,
    app_id int references application on delete restrict,
    program_id int references package_program on delete restrict,
    collection_id int not null references collection on delete restrict,
    uninstall boolean not null default false,
    required boolean not null,
    available_at timestamptz not null,
    deadline timestamptz,
    any_time boolean not null default false,       -- may run outside maintenance windows
    restart boolean not null default false,        -- may restart the computer after a countdown
    quiet boolean not null default false,
    enabled boolean not null default true,
    run_no int not null default 1,
    created_by text not null,
    created_at timestamptz not null default now(),
    check ((app_id is null) <> (program_id is null)), check (required = (deadline is not null)), check (not uninstall or (required and app_id is not null))
);
create unique index deployment_app on deployment (app_id, collection_id);
create unique index deployment_program on deployment (program_id, collection_id);
create index deployment_collection on deployment (collection_id);
create table deployment_status (
    deployment_id int not null references deployment on delete cascade,
    device_id int not null references device on delete cascade,
    run_no int not null,
    state text not null,
    code int,
    message text not null default '',
    changed_at timestamptz not null,
    primary key (deployment_id, device_id)
);
create index deployment_status_device on deployment_status (device_id);

create table collection_window (
    id int generated always as identity primary key,
    collection_id int not null references collection on delete cascade,
    name text not null,
    days int not null check (days between 1 and 127),
    start_minute int not null check (start_minute between 0 and 1439),
    minutes int not null check (minutes between 15 and 1440)
);
create index collection_window_collection on collection_window (collection_id);
alter table client_settings add column restart_minutes int not null default 60 check (restart_minutes between 5 and 1440);
