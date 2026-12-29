-- Earlier versions of images can be kept and used again.
alter table content add column source text not null default '';       -- the file that this version was read from
alter table content add column editions jsonb;                       -- for images: what was in this version
alter table content add column note text not null default '';
alter table content add column pinned boolean not null default false;-- never deleted automatically
alter table os_image add column keep int not null default 3 check (keep between 1 and 20);
update content c set editions = i.editions, source = p.source from package p join os_image i on i.id = p.image_id where c.id = p.content_id;
