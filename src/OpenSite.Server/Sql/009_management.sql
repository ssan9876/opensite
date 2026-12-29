-- BitLocker recovery passwords. They outlive the device, because a disk may be needed after its computer was deleted.
create table recovery_key (
    id int generated always as identity primary key,
    device_id int references device on delete set null,
    device_name text not null,
    drive text not null,
    key_id uuid not null unique,
    box bytea not null,
    saved_at timestamptz not null default now()
);
create index recovery_key_device on recovery_key (device_id);
