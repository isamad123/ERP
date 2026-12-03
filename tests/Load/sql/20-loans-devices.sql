-- S1.52 load generator, step 2: one employee in five has a loan (a copy of the template's approved and paid-out loan, its installments and ledger), and the
-- first {{mapped}} employees are users of the push devices (copies of the template's device map, spread over the devices).
insert into hrm.loans
select r.*
from load_people p
join hrm.loans t on t.employment_id = '{{loan_template}}'::uuid,
lateral jsonb_populate_record(null::hrm.loans, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:o:' || p.g)::uuid, 'employment_id', p.employment_id, 'loan_no', 'LL' || lpad(p.g::text, 6, '0'), 'workflow_instance_id', null,
    'guarantor_employment_id', null)) r
where p.g % 5 = 0;

insert into hrm.loan_installments
select r.*
from load_people p
join hrm.loans l on l.employment_id = '{{loan_template}}'::uuid
join hrm.loan_installments t on t.loan_id = l.id,
lateral jsonb_populate_record(null::hrm.loan_installments, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:oi:' || p.g || ':' || t.seq)::uuid, 'loan_id', md5('{{seed}}:o:' || p.g)::uuid)) r
where p.g % 5 = 0;

insert into hrm.loan_transactions
select r.*
from load_people p
join hrm.loans l on l.employment_id = '{{loan_template}}'::uuid
join hrm.loan_transactions t on t.loan_id = l.id,
lateral jsonb_populate_record(null::hrm.loan_transactions, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:ot:' || p.g || ':' || t.id)::uuid, 'loan_id', md5('{{seed}}:o:' || p.g)::uuid)) r
where p.g % 5 = 0;

insert into hrm.device_user_maps (id, company_id, device_id, device_user_no, employment_id, consent_at, valid_from, valid_to, created_at, created_by, updated_at, updated_by,
                                  row_version, removal_due_at, removal_done_at) -- device_scope is a generated column
select r.id, r.company_id, r.device_id, r.device_user_no, r.employment_id, r.consent_at, r.valid_from, r.valid_to, r.created_at, r.created_by, r.updated_at, r.updated_by,
       r.row_version, r.removal_due_at, r.removal_done_at
from load_people p
join hrm.device_user_maps t on t.employment_id = '{{map_template}}'::uuid,
lateral (select ('{{devices}}'::uuid[])[1 + p.g % {{device_count}}] as device) d,
lateral jsonb_populate_record(null::hrm.device_user_maps, to_jsonb(t) || jsonb_build_object(
    'id', md5('{{seed}}:m:' || p.g)::uuid, 'employment_id', p.employment_id, 'device_id', d.device, 'device_user_no', 'L' || p.g)) r
where p.g <= {{mapped}};
