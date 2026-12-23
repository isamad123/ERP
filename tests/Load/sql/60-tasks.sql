-- S1.76c load generator for Release 1.1, step 6: field tasks. {{tasks}} tasks at rest in every status over the last 120 days (copies of a task the real services made, worked and
-- approved, as TaskPerformanceTests writes them), and {{fresh}} tasks assigned three days ago and not yet touched, one per phone of the traffic scenarios.
insert into hrm.tasks
select r.*
from hrm.tasks t, generate_series(1, {{tasks}}) g,
     lateral (select g % 10 as m, timestamptz '{{now}}' - make_interval(days => 1 + g % 120, hours => g % 24) as made) k,
     lateral jsonb_populate_record(null::hrm.tasks, to_jsonb(t) || jsonb_build_object('id', md5('{{seed}}:tk:' || g)::uuid, 'task_no', 'TSK-L-' || g,
        'status', (array['assigned','acknowledged','in_progress','on_hold','submitted','returned','completed','completed','closed','rejected'])[1 + k.m],
        'closure_reason', case when k.m = 8 then 'completed_archived' else null end,
        'priority', (array['low','normal','high','urgent'])[1 + g % 4], 'org_unit_id', ('{{units}}'::uuid[])[1 + g % {{unit_count}}], 'workflow_instance_id', null,
        'due_at', timestamptz '{{now}}' + make_interval(days => (g % 60) - 30), 'created_at', k.made, 'updated_at', k.made, 'rework_count', case when g % 7 = 0 then 1 else 0 end,
        'acknowledged_at', k.made + interval '2 hours', 'started_at', k.made + interval '4 hours', 'submitted_at', case when k.m >= 4 then k.made + interval '1 day' else null end,
        'completed_at', case when k.m in (6, 7, 8) then k.made + interval '2 days' else null end, 'closed_at', case when k.m = 8 then k.made + interval '3 days' else null end,
        'reassign_flagged_at', null, 'row_version', 1)) r
where t.id = '{{task_template}}'::uuid;

insert into hrm.task_assignees
select r.*
from hrm.task_assignees t, generate_series(1, {{tasks}}) g,
     lateral (select timestamptz '{{now}}' - make_interval(days => 1 + g % 120, hours => g % 24) as made) k,
     lateral jsonb_populate_record(null::hrm.task_assignees, to_jsonb(t) || jsonb_build_object('id', md5('{{seed}}:ta:' || g)::uuid, 'task_id', md5('{{seed}}:tk:' || g)::uuid,
        'employment_id', md5('{{seed}}:e:' || (1 + g % {{clones}}))::uuid, 'created_at', k.made, 'row_version', 1)) r
where t.task_id = '{{task_template}}'::uuid;

insert into hrm.task_submissions
select r.*
from hrm.task_submissions t, generate_series(1, {{tasks}}) g,
     lateral (select g % 10 as m, timestamptz '{{now}}' - make_interval(days => 1 + g % 120, hours => g % 24) as made) k,
     lateral jsonb_populate_record(null::hrm.task_submissions, to_jsonb(t) || jsonb_build_object('id', md5('{{seed}}:ts:' || g)::uuid, 'task_id', md5('{{seed}}:tk:' || g)::uuid,
        'employment_id', md5('{{seed}}:e:' || (1 + g % {{clones}}))::uuid, 'revision_no', 1,
        'status', (array['submitted','returned','approved','approved','approved','rejected'])[k.m - 3], 'submitted_at', k.made + interval '1 day',
        'decided_at', case when k.m = 4 then null else k.made + interval '1 day' + make_interval(hours => 1 + g % 72) end, 'row_version', 1)) r
where g % 10 >= 4 and t.task_id = '{{task_template}}'::uuid;

insert into hrm.task_activity
select r.*
from hrm.task_activity t, generate_series(1, {{tasks}}) g,
     lateral (select timestamptz '{{now}}' - make_interval(days => 1 + g % 120, hours => g % 24) + interval '1 hour' as at) k,
     lateral jsonb_populate_record(null::hrm.task_activity, to_jsonb(t) || jsonb_build_object('id', md5('{{seed}}:tv:' || g)::uuid, 'task_id', md5('{{seed}}:tk:' || g)::uuid,
        'captured_at', k.at, 'received_at', k.at)) r
where t.id = (select id from hrm.task_activity where task_id = '{{task_template}}'::uuid and kind = 'status' order by captured_at limit 1);

-- Fresh tasks: copies of a task the real services drafted and assigned a moment ago, moved back three days so what a phone captured last night comes after the assignment.
insert into hrm.tasks
select r.*
from hrm.tasks t, generate_series(1, {{fresh}}) g,
     lateral jsonb_populate_record(null::hrm.tasks, to_jsonb(t) || jsonb_build_object('id', md5('{{seed}}:tf:' || g)::uuid, 'task_no', 'TSK-F-' || g,
        'created_at', timestamptz '{{now}}' - interval '3 days', 'updated_at', timestamptz '{{now}}' - interval '3 days', 'row_version', 1)) r
where t.id = '{{fresh_template}}'::uuid;

insert into hrm.task_assignees
select r.*
from hrm.task_assignees t, generate_series(1, {{fresh}}) g,
     lateral jsonb_populate_record(null::hrm.task_assignees, to_jsonb(t) || jsonb_build_object('id', md5('{{seed}}:fa:' || g)::uuid, 'task_id', md5('{{seed}}:tf:' || g)::uuid,
        'employment_id', md5('{{seed}}:e:' || (1 + (g - 1) % {{clones}}))::uuid, 'created_at', timestamptz '{{now}}' - interval '3 days', 'row_version', 1)) r
where t.task_id = '{{fresh_template}}'::uuid;

insert into hrm.task_activity
select r.*
from hrm.task_activity t, generate_series(1, {{fresh}}) g,
     lateral jsonb_populate_record(null::hrm.task_activity, to_jsonb(t) || jsonb_build_object('id', md5('{{seed}}:fv:' || t.id || ':' || g)::uuid, 'task_id', md5('{{seed}}:tf:' || g)::uuid,
        'captured_at', timestamptz '{{now}}' - interval '3 days', 'received_at', timestamptz '{{now}}' - interval '3 days')) r
where t.task_id = '{{fresh_template}}'::uuid;
