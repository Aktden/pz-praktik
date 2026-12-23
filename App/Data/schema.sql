create table if not exists posts (
    id text primary key, author text not null, kind text not null, body text not null,
    created date not null, hidden boolean not null default false
);
create table if not exists bans (author text primary key, since timestamptz default now());
create table if not exists reasons (
    id int primary key, title text not null, weight int not null check(weight>0), note text
);
create table if not exists moderators (
    id text primary key, nick text not null, shift text, specialty text, active boolean not null
);
create table if not exists complaints (
    id text primary key, post text references posts not null, reason int references reasons not null,
    sender text not null, created date not null, status text not null
        check (status in ('Открыта','В работе','Решена'))
);
create index if not exists by_post on complaints(post,status);
create table if not exists verdicts (
    complaint text primary key references complaints,
    moderator text not null references moderators,
    choice text not null check(choice in ('Отклонить','Скрыть','Заблокировать')),
    decided timestamptz not null default now()
);
create table if not exists access_list (
    ip text primary key, label text not null, role text not null, expires timestamptz
);
create table if not exists audit (
    id bigint generated always as identity primary key,
    at_time timestamptz default now(), ip text not null, role text, action text, code int
);
create index if not exists audit_ip on audit(ip,id desc);
create table if not exists imports (
    id int generated always as identity primary key, at_time timestamptz default now(),
    added int, skipped int, errors text[] not null
);

-- В работе тоже остаются в очереди до принятия решения.
create or replace view priority_queue as
with pending as (
    select c.*, count(*) filter(where status='Открыта') over(partition by post) as opened
    from complaints c where status <> 'Решена'
)
select c.*, p.author, p.body, p.hidden, r.title, r.weight,
       c.opened*r.weight as score
from pending c join posts p on p.id=c.post join reasons r on r.id=c.reason;
