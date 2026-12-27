-- Driver packages are packages, so they are distributed and checked like any other content. Their .inf files are listed when they are read.
alter table package add column is_driver boolean not null default false;
alter table package add column models text[] not null default '{}';           -- computers that get the whole package; * stands for anything
alter table package add check (not is_driver or (app_type_id is null and image_id is null));
drop index package_name;
create unique index package_name on package (lower(name), lower(version)) where app_type_id is null and image_id is null and not is_driver;
create unique index package_driver_name on package (lower(name), lower(version)) where is_driver;
create table driver (
    id int generated always as identity primary key,
    package_id int not null references package on delete cascade,
    inf text not null,                             -- path inside the package
    class text not null,
    provider text not null,
    version text not null,
    released text not null,
    architectures text[] not null,
    hardware_ids text[] not null,
    unique (package_id, inf)
);
create index driver_ids on driver using gin (hardware_ids);
create table boot_image_driver (
    image_id int not null references os_image on delete cascade,
    package_id int not null references package on delete restrict,
    primary key (image_id, package_id)
);
alter table task_sequence_use add column package_id int references package on delete restrict;
alter table task_sequence_use drop constraint task_sequence_use_check;
alter table task_sequence_use add check (num_nonnulls(image_id, app_id, program_id, package_id) = 1);

-- What a sequence does, worked out from its steps when it is saved
alter table task_sequence add column erases boolean not null default true;
alter table task_sequence add column in_windows boolean not null default false;   -- starts in the installed Windows instead of Windows PE
alter table task_sequence add column captures boolean not null default false;
alter table deployment add column start text not null default 'network' check (start in ('network', 'windows', 'both'));   -- from where computers may start it
alter table osd_run add column captures boolean not null default false;            -- this run may send an image to the site

-- Names are unique in any case. Hidden values are encrypted and shown to nobody.
create table variable (
    id int generated always as identity primary key,
    device_id int references device on delete cascade,
    collection_id int references collection on delete cascade,
    name text not null,
    value text,
    box bytea,
    check (num_nonnulls(device_id, collection_id) = 1),
    check (num_nonnulls(value, box) = 1)
);
create unique index variable_device on variable (device_id, lower(name)) where device_id is not null;
create unique index variable_collection on variable (collection_id, lower(name)) where collection_id is not null;

-- Lets a computer that its agent restarts into Windows PE start that one deployment there, without the password
create table osd_key (
    device_id int primary key references device on delete cascade,
    deployment_id int not null references deployment on delete cascade,
    hash bytea not null,
    expires_at timestamptz not null default now() + interval '2 days'
);
