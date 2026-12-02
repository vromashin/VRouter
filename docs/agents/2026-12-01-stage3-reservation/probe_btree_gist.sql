\pset pager off
\echo '--- поддерживаемые типы btree_gist ---'
select opcname from pg_opclass where opcmethod = (select oid from pg_am where amname='gist')
  and opcname in ('uuid_ops','int8_ops','text_ops','timestamptz_ops');
\echo '--- проверка exclusion на uuid + timestamptz ---'
begin;
create temp table probe_res (
  id uuid primary key,
  resource_id uuid not null,
  start_time timestamptz not null,
  end_time timestamptz not null,
  status smallint not null,
  constraint probe_ex exclude using gist (
    resource_id with =,
    tstzrange(start_time, end_time, '[)') with &&
  ) where (status in (1,2))
);
insert into probe_res values (gen_random_uuid(), '11111111-1111-1111-1111-111111111111',
  now(), now() + interval '1 minute', 1);
\echo '--- вторая запись на тот же ресурс должна упасть ---'
insert into probe_res values (gen_random_uuid(), '11111111-1111-1111-1111-111111111111',
  now() + interval '30 seconds', now() + interval '2 minutes', 1);
rollback;
\echo '--- версия PostgreSQL ---'
select version();
