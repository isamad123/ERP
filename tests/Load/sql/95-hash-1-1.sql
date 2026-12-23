-- S1.76c: the data hash of steps 5 and 6: the keys and the varied values of the phones and the tasks, without the moments of the run (the same seed on the same day gives the same hash).
select md5(string_agg(part, '|' order by part))
from (
    select 'phones:' || md5(string_agg(d.id || ':' || d.user_id || ':' || e.id || ':' || s.id || ':' || u.language, ',' order by d.id)) as part
    from load_phones p join iam.devices d on d.id = p.device_id join iam.users u on u.id = p.user_id join iam.sessions s on s.id = p.session_id
    join hrm.employments e on e.id = p.employment_id and e.user_ref = p.user_id
    union all
    select 'acknowledged:' || md5(string_agg(a.id || ':' || a.employment_id || ':' || a.version_no, ',' order by a.id)) from hrm.location_acknowledgements a join load_phones p on p.employment_id = a.employment_id
    union all
    select 'notes:' || md5(string_agg(n.id || ':' || n.user_id || ':' || n.title, ',' order by n.id)) from ntf.in_app_items n where n.event_code = 'test.note' and n.title like 'Load note %'
    union all
    select 'tasks:' || md5(string_agg(t.id || ':' || t.task_no || ':' || t.status || ':' || t.priority || ':' || a.employment_id, ',' order by t.id))
    from hrm.tasks t join hrm.task_assignees a on a.task_id = t.id where t.task_no like 'TSK-L-%' or t.task_no like 'TSK-F-%'
    union all
    select 'submissions:' || md5(string_agg(s.id || ':' || s.status, ',' order by s.id)) from hrm.task_submissions s join hrm.tasks t on t.id = s.task_id where t.task_no like 'TSK-L-%'
) q
