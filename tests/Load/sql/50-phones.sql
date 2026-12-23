-- S1.76c load generator for Release 1.1, step 5: everybody has a user, the baseline roles of an employee (employee and business user), a registered phone and a device-bound session (what S1.61a's sign-in writes), and
-- has accepted the company's location notice. Keys are functions of the seed and the copy's number, like steps 0 to 4. The sealed push tokens are added by the generator itself
-- (Release11World), because each is encrypted for its own phone.
-- Placeholders (a name in double braces) are filled by the generator with values it made itself (keys, dates, numbers): never user input.
drop table if exists load_phones;
create temp table load_phones as
select g, md5('{{seed}}:e:' || g)::uuid as employment_id, md5('{{seed}}:u:' || g)::uuid as user_id, md5('{{seed}}:w:' || g)::uuid as device_id, md5('{{seed}}:z:' || g)::uuid as session_id
from generate_series(1, {{clones}}) g;
create unique index on load_phones (g);
create unique index on load_phones (employment_id);
analyze load_phones;

insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
select user_id, 'load' || g, 'load' || g || '@load.test', 'Load Person ' || g, case when g % 2 = 0 then 'ur' else 'en' end, 'Asia/Karachi', false, 'active', '{{now}}', '{{system}}', '{{now}}', '{{system}}'
from load_phones;

insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
select md5('{{seed}}:ur:' || r.code || ':' || p.g)::uuid, p.user_id, r.id, null, 'load test', date '{{today}}' - 30, null, '{{now}}', '{{system}}', '{{now}}', '{{system}}'
from load_phones p cross join (select id, code from iam.roles where code in ('employee', 'business_user') and not is_deleted) r;

insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
select device_id, user_id, 'load-' || md5('{{seed}}:in:' || g), 'android', '1.4.0', 'Load phone', 'trusted', '{}'::jsonb, '{{now}}', '{{now}}', '{{now}}', user_id, '{{now}}', user_id
from load_phones;

insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
select session_id, user_id, '{{now}}', '{{now}}', timestamptz '{{now}}' + interval '30 days', 'load-' || md5('{{seed}}:rt:' || g), device_id, '{{now}}', user_id
from load_phones;

update hrm.employments e set user_ref = p.user_id from load_phones p where e.id = p.employment_id;

insert into hrm.location_acknowledgements (id, company_id, employment_id, notice_id, version_no, language, acknowledged_at, device_id, created_at, created_by)
select md5('{{seed}}:la:' || p.g)::uuid, n.company_id, p.employment_id, n.id, n.version_no, n.language, n.published_at, p.device_id, n.published_at, p.user_id
from load_phones p
join hrm.location_notices n on n.company_id = '{{company}}'::uuid and n.status = 'published' and n.language = 'en';

-- The phones of the sync scenario hold {{old_notes}} rows of the sync entity already and may read it (the delta protocol's test entity: no module offers one in 1.1, R-1811).
insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
select md5('{{seed}}:un:' || p.g)::uuid, p.user_id, '{{sync_role}}'::uuid, null, 'load test', date '{{today}}' - 30, null, '{{now}}', '{{system}}', '{{now}}', '{{system}}'
from load_phones p where p.g <= {{sync_phones}};

insert into ntf.in_app_items (id, user_id, event_code, title, body, created_at, created_by, updated_at, updated_by, row_version)
select md5('{{seed}}:no:' || p.g || ':' || i)::uuid, p.user_id, 'test.note', 'Load note ' || i, 'Load body', t.at, p.user_id, t.at, p.user_id, 1
from load_phones p cross join generate_series(1, {{old_notes}}) i
cross join lateral (select timestamptz '{{now}}' - interval '2 days' - make_interval(mins => i) as at) t
where p.g <= {{sync_phones}};
