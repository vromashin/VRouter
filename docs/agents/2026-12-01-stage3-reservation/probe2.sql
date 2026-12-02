\pset pager off
\echo '--- gist opclasses ---'
select opcname, opcintype::regtype as t
from pg_opclass
where opcmethod = (select oid from pg_am where amname = 'gist')
order by 1;
\echo '--- exclusion uuid + tstzrange ---'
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
  ) where (status in (1, 2))
);
insert into probe_res values (gen_random_uuid(), '11111111-1111-1111-1111-111111111111', now(), now() + interval '1 minute', 1);
savepoint before_conflict;
insert into probe_res values (gen_random_uuid(), '11111111-1111-1111-1111-111111111111', now() + interval '30 seconds', now() + interval '2 minutes', 1);
\echo '--- вторая вставка ПРОШЛА, ограничение не сработало ---'
rollback to savepoint before_conflict;
\echo '--- повтор с ожиданием ошибки ---'
insert into probe_res values (gen_random_uuid(), '11111111-1111-1111-1111-111111111111', now(), now() + interval '1 minute', 1);
rollback;
