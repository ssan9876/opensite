-- Administrators limited to some collections. No rows means no limit, so a collection that is a limit cannot be deleted.
create table admin_user_scope (
    user_id int not null references admin_user on delete cascade,
    collection_id int not null references collection on delete restrict,
    primary key (user_id, collection_id)
);
create index admin_user_scope_collection on admin_user_scope (collection_id);
-- These collections and every collection that is limited by them, directly or through others
create function scope_collections(roots int[]) returns setof int language sql stable as $$
    with recursive s(id) as (select id from collection where id = any(roots) union select c.id from collection c join s on c.limiting_id = s.id) select id from s
$$;
-- "No limit" is null
create function collection_in_scope(collection int, roots int[]) returns boolean language sql stable as $$
    select roots is null or collection in (select scope_collections(roots))
$$;
create function device_in_scope(device int, roots int[]) returns boolean language sql stable as $$
    select roots is null or exists (select 1 from collection_member m where m.device_id = device and m.collection_id = any(roots))
$$;

-- Programs that run again, counted from the deadline in the computer's own time, and downloads ahead of the deadline
alter table deployment add column early boolean not null default false;
alter table deployment add column repeat_unit text check (repeat_unit in ('days', 'weeks', 'months'));
alter table deployment add column repeat_every int check (repeat_every between 1 and 365);
alter table deployment add constraint deployment_repeat check ((repeat_unit is null) = (repeat_every is null) and (repeat_unit is null or (required and program_id is not null)));

-- Collections of directory users. What is deployed to one goes to the computer on which such a user is signed in.
alter table collection add column users boolean not null default false;
insert into collection (name, description, built_in, users) values ('All Users', 'Every user found in Active Directory.', true, true);
create table collection_user (
    collection_id int not null references collection on delete cascade,
    user_id int not null references directory_user on delete cascade,
    added_at timestamptz not null default now(),
    primary key (collection_id, user_id)
);
create index collection_user_user on collection_user (user_id);
alter table collection_rule add column user_id int references directory_user on delete cascade;
alter table collection_rule drop constraint collection_rule_check;
alter table collection_rule add constraint collection_rule_check check ((kind = 'direct') = (num_nonnulls(device_id, user_id) = 1) and (kind in ('include', 'exclude')) = (other_id is not null) and (kind = 'query') = (query is not null));
create index directory_user_name on directory_user (lower(user_name));
create index device_user on device (lower(user_name)) where user_name <> '';
-- The computers that get what is deployed to a collection
create view collection_target as
    select collection_id, device_id from collection_member
    union all
    select m.collection_id, d.id from device d join directory_user u on lower(u.user_name) = lower(split_part(d.user_name, '\', 2)) and u.enabled
        join directory x on x.id = u.directory_id and lower(x.netbios_name) = lower(split_part(d.user_name, '\', 1)) join collection_user m on m.user_id = u.id;

-- Automatic upgrades
alter table client_settings add column upgrade_collection int references collection on delete set null;
alter table device add column upgrade_error text not null default '';
alter table distribution_point add column auto_upgrade boolean not null default true;
alter table distribution_point add column upgrade_error text not null default '';

create table backup_settings (
    id int primary key default 1 check (id = 1),
    folder text not null default '',              -- empty: no scheduled backup
    hour int not null default 2 check (hour between 0 and 23),
    keep int not null default 7 check (keep between 1 and 365),
    password bytea,
    last_attempt timestamptz,
    last_success timestamptz,
    last_file text not null default '',
    last_error text not null default ''
);
insert into backup_settings default values;
