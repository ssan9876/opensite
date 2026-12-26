-- Operating system images and boot images. Their file is a package that belongs to them, so it is distributed and checked like any other content.
create table os_image (
    id int generated always as identity primary key,
    kind text not null check (kind in ('os', 'boot')),
    name text not null,
    description text not null default '',
    boot_index int not null default 1 check (boot_index between 1 and 100),  -- which image inside a boot file to start
    editions jsonb not null default '[]',                                    -- what the file says about the images in it
    created_by text not null,
    created_at timestamptz not null default now()
);
create unique index os_image_name on os_image (kind, lower(name));
alter table package add column image_id int unique references os_image on delete cascade;
alter table package add column inner_path text not null default '';          -- a file inside the source, when that is an ISO image
alter table package add check (app_type_id is null or image_id is null);
drop index package_name;
create unique index package_name on package (lower(name), lower(version)) where app_type_id is null and image_id is null;

create table task_sequence (
    id int generated always as identity primary key,
    name text not null,
    description text not null default '',
    boot_image_id int not null references os_image on delete restrict,
    steps jsonb not null,
    revision int not null default 1,
    created_by text not null,
    created_at timestamptz not null default now(),
    changed_at timestamptz not null default now()
);
create unique index task_sequence_name on task_sequence (lower(name));
-- What the steps use, so that it cannot be deleted while a sequence needs it
create table task_sequence_use (
    sequence_id int not null references task_sequence on delete cascade,
    image_id int references os_image on delete restrict,
    app_id int references application on delete restrict,
    program_id int references package_program on delete restrict,
    check (num_nonnulls(image_id, app_id, program_id) = 1)
);
create index task_sequence_use_sequence on task_sequence_use (sequence_id);
create table task_sequence_secret (
    sequence_id int not null references task_sequence on delete cascade,
    step text not null,
    setting text not null,
    box bytea not null,
    primary key (sequence_id, step, setting)
);

alter table deployment add column sequence_id int references task_sequence on delete restrict;
alter table deployment drop constraint deployment_check;
alter table deployment add constraint deployment_what check (num_nonnulls(app_id, program_id, sequence_id) = 1);
create unique index deployment_sequence on deployment (sequence_id, collection_id);

-- Computers that the site does not know have no device record, so this collection never shows members
alter table collection add column unknown boolean not null default false;
alter table collection add column protected boolean not null default false;   -- its members are never offered an operating system
insert into collection (name, description, built_in, unknown) values ('All Unknown Computers', 'Computers that the site has no record of. Deploy a task sequence here to let them install one from the network.', true, true);

alter table device add column macs text[] not null default '{}';
create index device_macs on device using gin (macs);
alter table enrollment_token add column device_id int references device on delete cascade;

create table osd_run (
    id uuid primary key default gen_random_uuid(),
    deployment_id int references deployment on delete set null,
    device_id int not null references device on delete cascade,
    sequence_id int references task_sequence on delete set null,
    sequence_name text not null,
    run_no int not null,
    secret_hash bytea unique,                      -- cleared when the run has ended
    manifests text[] not null,
    state text not null default 'Running' check (state in ('Running', 'Succeeded', 'Failed')),
    repeat boolean not null default false,         -- an administrator allowed the deployment again
    step int not null default 0,
    steps int not null default 0,
    message text not null default '',
    percent int,
    log text not null default '',
    addresses text[] not null default '{}',
    started_at timestamptz not null default now(),
    changed_at timestamptz not null default now(),
    expires_at timestamptz not null
);
create index osd_run_device on osd_run (device_id, deployment_id);
create table osd_settings (
    id int primary key default 1 check (id = 1),
    unknown_computers boolean not null default false,
    password bytea,
    max_required int not null default 25 check (max_required between 1 and 100000),
    command_prompt boolean not null default false,
    run_hours int not null default 12 check (run_hours between 1 and 168)
);
insert into osd_settings default values;

alter table distribution_point add column pxe boolean not null default false;
alter table distribution_point add column pxe_delay int not null default 0 check (pxe_delay between 0 and 30);
alter table distribution_point add column pxe_status text;
