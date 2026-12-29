"""Test cases of the chapter "Field tasks". Make the files with: python3 docs/testing/tools/make_cases.py docs/testing/tools/source/tasks.py"""
NAME, PREFIX = 'tasks', 'TSK'
TITLE = 'Test cases: Field tasks'
CHAPTER = 'Release 1 functionality: Field tasks'
CASES = []


def c(function, reqs, title, role, prep, steps, expected, via='web', area='functional', prio='medium', auto=()):
    CASES.append((function, reqs, title, role, prep, steps, expected, via, area, prio, list(auto)))


B = 'Base data.'
HR, MG, EM = 'HR (Sana)', 'Line manager (Hamza)', 'Employee (Ayesha)'
TYPE = 'The task type "Customer visit" asks for 1 photograph, a summary and the step "Meet the customer".'
GIVEN = TYPE + ' Hamza gave Ayesha a visit, due next week.'
WORK = GIVEN + ' She has started it.'
SENT = GIVEN + ' She handed it in.'


def t(n):
    return 'FR-HRM-TFA-%02d' % n


F = '01 Task types and templates'
c(F,t(7),'A new task type',HR,B,'1. People > Task types and templates, "New task type": code visit, names in both languages, 1 photograph, summary required, one step. Save.','The type is listed as version 1, "In force".',prio='high',auto=['tasks.test.tsx :: makes a new type with a code and a name; the location policy starts with no moment ticked','field-tasks.spec.ts :: FR-HRM-TFA-07, -01 a manager makes a task type and a draft task through the screens, and the draft waits on the assignment page'])
c(F,t(7),'A change is a new version',HR,GIVEN,'1. "Change (new version)": ask for 2 photographs.\n2. Open the task given before.','Version 2 is in force. The old task still asks for 1 photograph.',prio='high',auto=['TaskTests.FR_HRM_TFA_66_types_and_templates_are_versioned_and_move_as_a_package','tasks.test.tsx :: lists the types with their version and sends a change as the next version with the row version it saw'])
c(F,t(66),'Move types to another installation',HR,TYPE,'1. Part "Package": export. Import it with "preview" first.\n2. Choose a wrong file.','1: the preview names what will be made, then it is imported. 2: refused.',auto=['tasks.test.tsx :: previews a package before anything is written, then imports it; a wrong file is refused in words','TaskTests.FR_HRM_TFA_66_types_and_templates_are_versioned_and_move_as_a_package'])
c(F,t(8),'A manager starts from a template',MG,'HR made the template "Weekly visit".','1. People > Field tasks, "New task".','"Start from a template" offers Weekly visit.',prio='medium')
c(F,t(8),'A task that repeats every week',HR,TYPE,'1. Look for a way to make the task again every week.','A repeat can be set up.',prio='medium')
c(F,t(7),'Who sets up types',MG+' and '+EM,B,'1. Type the address /tasks/setup.\n2. Send POST /api/hrm/task-types.','The page says that this person has no access; 403.',area='access',prio='high',auto=['tasks.test.tsx :: is denied without either right'])
F = '02 Make a task and give it out'
c(F,t(1)+', '+t(2),'Make a task and give it to one person',MG,TYPE,'1. "New task": type Customer visit, title, due next week. "Save the draft".\n2. Employee number E-104, "Check who it reaches", "Assign".','A number TSK-year-000001. State "Assigned". Ayesha gets a notice.',prio='critical',auto=['tasks.test.tsx :: makes a draft with the due time in the company’s zone and the checkpoints as typed','field-tasks.spec.ts :: FR-HRM-TFA-07, -01 a manager makes a task type and a draft task through the screens, and the draft waits on the assignment page'])
c(F,t(7),'The type rules come with the task',MG,'The type has a compulsory step, "each person separately" and "reviewed by the person who assigned it".','1. "New task", choose the type. Read the form. Save and assign.\n2. Open the task.','The step, the completion rule and the reviewer of the type are filled in.',prio='critical')
c(F,t(3),'A task without a due date',MG,TYPE,'1. Save a draft without a due date and assign it.','The form asks for the date, or the refusal names it.',prio='high')
c(F,t(3),'A due date in the past',MG,TYPE,'1. A draft due last month. Assign it.','Refused, or a warning before it is given.',prio='low')
c(F,t(2),'Give to my team',MG,TYPE,'1. Choose "A manager\'s direct team" with E-103, check, assign.','Ayesha, Bilal and Nadia are named. Hamza is not.',prio='high',auto=['TaskTests.FR_HRM_TFA_14_shared_tasks_reassignment_keeps_history_and_a_dependency_blocks_the_start'])
c(F,t(11),'New members of a team',MG,'A team task was given before a new person joined the team.','1. "Add new team members".','Only the new person is added.',auto=['TaskInsightTests.FR_HRM_TFA_11_refresh_assignees_adds_only_the_people_who_joined_the_team_and_the_same_checks_apply'])
c(F,t(9),'Somebody outside my team',MG,TYPE,'1. Assign to E-107 (Sales).','Refused: some of these people are outside the people you may assign tasks to. Nothing changes.',area='access',prio='critical',auto=['TaskTests.FR_HRM_TFA_09_a_manager_assigns_only_within_scope_and_a_reviewer_is_never_an_assignee_or_the_assigner'])
c(F,t(10),'Warning for leave',MG,'Ayesha has approved leave before the due date.','1. Choose Ayesha, "Check who it reaches".','A warning names her days of leave. The task can still be given.',prio='critical',auto=['tasks.test.tsx :: checks who an assignment reaches and warns about leave before assigning; assign stays off until it was checked'])
c(F,t(13),'Everybody told once',MG,TYPE,'1. Give a task to two people. Read their notices.','Each gets one notice with number, title and due date.',auto=['TaskNoticeTests.FR_HRM_TFA_61_an_assignment_a_reassignment_a_comment_and_a_review_outcome_reach_the_right_people_with_no_text_of_the_work'])
c(F,t(12),'Import tasks from a spreadsheet',HR,TYPE,'1. People > Field tasks, "Import from a spreadsheet": two good rows and one bad. Check, then import.','The bad row is named. Two tasks are made; the check run takes no number.',auto=['TaskImportTests.FR_HRM_TFA_12_a_spreadsheet_makes_and_assigns_one_task_per_good_row_names_the_bad_rows_and_the_check_run_takes_no_number'])
c(F,t(1),'Employees make no tasks',EM,B,'1. Type /tasks/new.\n2. Send POST /api/hrm/tasks.','No access; 403.',area='access',prio='high',auto=['TaskInsightTests.FR_HRM_TFA_52_every_gated_view_is_refused_to_the_employee_who_holds_none_of_the_permissions'])
c(F,t(14),'Change a draft and give it at the same time','Two managers or manager and HR',GIVEN.replace('gave Ayesha','prepared for Ayesha'),'At the same moment:\n1. One changes the title.\n2. The other assigns it.','One succeeds; the other is told to reload.',area='concurrency')
F = '03 Do a task'
c(F,t(26)+', '+t(27),'Accept, start, progress',EM,GIVEN,'1. My space > My field tasks, open it, "Acknowledge", "Start the work".\n2. "Record progress": text, 30 minutes.','"In progress"; the history shows each step with its time.',prio='critical',auto=['tasks.test.tsx :: offers only acknowledge on an assigned task and sends it with the row version','tasks.test.tsx :: on work in progress offers progress, checkpoints, submit and "cannot be performed"; a checkpoint is completed with its note'])
c(F,t(17),'The history says who',MG,SENT+' Hamza returned it.','1. Tab "History and comments".','Each line names the person.',prio='high')
c(F,t(19),'Something is missing',EM,WORK,'1. "Submit for review" with no photo and no step ticked.','The window lists what is missing; "Submit" stays grey.',prio='critical',auto=['tasks.test.tsx :: keeps "Submit" off until the evidence the task asks for is there, uploads each file to the task and then submits the file ids','TaskRulesTests.FR_HRM_TFA_19_submission_names_what_is_still_missing'])
c(F,t(19),'The count is written correctly',EM,WORK,'1. Open "Submit for review".','"1 photograph".',prio='low')
c(F,t(64),'A photo loses its position data',EM,WORK,'1. Hand in a photo that carries GPS data.\n2. The manager downloads it.','The file has no position or camera data.',prio='critical',auto=['TaskTests.FR_HRM_TFA_64_a_photograph_loses_its_gps_metadata_at_upload_and_only_the_assignee_and_reviewers_see_the_evidence','ImageMetadataTests.FR_HRM_TFA_64_a_jpeg_loses_its_exif_and_gps_block_and_keeps_its_picture'])
c(F,t(30),'Steps in order',EM,'A type with two steps, to be done in order.','1. Tick the second step first.','Refused until the first is done.',auto=['TaskRulesTests.FR_HRM_TFA_30_ordered_checkpoints_are_completed_in_order_free_ones_in_any'])
c(F,t(36),'It cannot be done',EM,GIVEN,'1. "Report: cannot be performed" without a reason, then with "Site closed".','1: refused. 2: the person who gave the task is told.',prio='high',auto=['TaskTests.FR_HRM_TFA_36_cannot_perform_goes_to_the_assigner_reviewers_notes_stay_hidden_from_the_assignee_and_reopen_needs_the_permission'])
c(F,t(68),'Who sees what',EM,GIVEN,'1. Tab "Who sees what".','It names who may see each part and says that nobody follows her position between events.',auto=['TaskInsightTests.FR_HRM_TFA_68_the_employee_sees_who_sees_what_of_their_task_and_nobody_else_is_told_it_exists'])
c(F,t(25),'My list and calendar',EM,'Three tasks, one overdue.','1. My field tasks: filter by priority; open "Calendar".','Only her tasks; the overdue one is marked.',auto=['tasks.test.tsx :: lists my tasks with status, priority, due date and an overdue mark, and hides closed work until asked','tasks.test.tsx :: asks the server for the filters the person sets and shows the calendar grouped by due date'])
c(F,t(25),'Never a colleague\'s task','Employee (Usman)',GIVEN,'1. Ask GET /api/hrm/tasks/{id} and its history.','Not found.','server','access','critical',['TaskInsightTests.FR_HRM_TFA_52_every_gated_view_is_refused_to_the_employee_who_holds_none_of_the_permissions'])
c(F,t(27),'Two people hand in a shared task','Ayesha and Bilal','One shared task for both, started.','At the same moment both press "Submit".','One submission is accepted; the other is told the task has changed.',area='concurrency',prio='high',auto=['TaskTests.FR_HRM_TFA_16_the_api_refuses_moves_outside_the_table_asks_reasons_and_serialises_parallel_moves'])
c(F,'FR-HRM-MOB-90, FR-HRM-TFA-34','Do a task without a connection',EM,GIVEN+' The phone is offline.','1. Phone, tab Tasks: acknowledge, start, progress.\n2. Connect.','The steps wait, then go in the same order, once.','phone',prio='high',auto=['TaskTests.FR_HRM_OFF_07_a_queued_submit_replayed_makes_one_result_and_a_queued_action_on_a_cancelled_task_is_a_conflict_kept_as_a_comment','TaskContractTests.FR_HRM_MOB_90_the_app_task_client_keeps_its_contract_with_the_server'])
F = '04 Review the work'
c(F,t(24)+', '+t(48),'Approve',MG,SENT,'1. Approvals, open the request. Look at summary and photo. "Approve".','"Completed"; Ayesha is told.',prio='critical',auto=['TaskTests.FR_HRM_TFA_48_the_acceptance_two_people_each_submit_with_photographs_one_is_approved_and_one_returned_with_a_comment'])
c(F,t(48),'Return and hand in again',MG+', then '+EM,SENT,'1. "Return for changes" without a reason, then with one.\n2. Ayesha works again and submits.','1: refused without a reason. 2: submission 2 waits; submission 1 and the reason stay visible.',prio='critical',auto=['tasks.test.tsx :: shows the reviewer what was submitted: summary, time, files and the signer, with a way to the task page','TaskTests.FR_HRM_TFA_48_the_acceptance_two_people_each_submit_with_photographs_one_is_approved_and_one_returned_with_a_comment'])
c(F,t(24),'Nobody decides the own work',EM,SENT,'1. Open Approvals and ask to approve her own task by server.','No request for her; refused.','server','access','critical',['TaskTests.FR_HRM_TFA_24_FR_XM_32_the_line_manager_who_assigned_reviews_and_a_returned_task_given_to_another_person_goes_to_review_again','TaskManifestTests.FR_HRM_TFA_24_FR_XM_32_the_review_route_names_the_reviewer_and_keeps_the_subjects_out'])
c(F,t(24),'No line manager',HR,'Zara, who has no line manager, handed in a task.','1. Sana opens Approvals.','The review waits for HR.',prio='high')
c(F,t(24),'Approve and reject at the same moment',MG,SENT,'At the same moment, in two browsers:\n1. "Approve".\n2. "Reject".','One decision counts; the other reads "This task has already been decided".',area='concurrency',prio='critical')
c(F,t(21),'Reopen a completed task',HR+' and '+MG,'A completed task.','1. Hamza tries to reopen it.\n2. Sana reopens without a reason, then with one.','1: refused. 2: needs a reason; then "In progress".',area='access',prio='high',auto=['TaskTests.FR_HRM_TFA_36_cannot_perform_goes_to_the_assigner_reviewers_notes_stay_hidden_from_the_assignee_and_reopen_needs_the_permission'])
c(F,t(21),'Close approved tasks by themselves',HR,'The setting "days until close" is 1; a task was approved two days ago.','1. Run the job.','The task is closed. With the setting unset nothing closes.',auto=['TaskJobTests.FR_HRM_TFA_21_approved_tasks_close_after_the_company_days_and_never_when_the_setting_is_unset'])
F = '05 Follow the tasks'
c(F,t(45)+', '+t(67),'Find tasks of my team',MG,'Several tasks in different states.','1. People > Field tasks: filter by state, then search E-104.','Only tasks of the team; the search finds hers.',prio='high',auto=['TaskInsightTests.FR_HRM_TFA_25_the_employee_filters_by_priority_and_due_dates_and_the_manager_finds_a_task_by_the_assignees_employee_number','tasks.test.tsx :: lists tasks in scope with their assignees and sends the filters; denied without the right'])
c(F,t(45),'Names in the lists',MG,'A task for two people.','1. Look at "Assigned to".','The names are shown with the numbers.',prio='low')
c(F,t(53),'A note for reviewers only',MG+', then '+EM,GIVEN,'1. Hamza writes a comment "Reviewers only".\n2. Ayesha reads the history.','She does not see it; Hamza does.',area='access',prio='critical',auto=['TaskTests.FR_HRM_TFA_36_cannot_perform_goes_to_the_assigner_reviewers_notes_stay_hidden_from_the_assignee_and_reopen_needs_the_permission'])
c(F,t(14),'Give to somebody else',MG,GIVEN,'1. "Reassign" to E-106 without a reason, then with one.\n2. Ayesha opens the old address.','1: refused without a reason. 2: not found for Ayesha; Nadia has the task and the history.',area='access',prio='high',auto=['TaskTests.FR_HRM_TFA_14_shared_tasks_reassignment_keeps_history_and_a_dependency_blocks_the_start'])
c(F,t(16),'Cancel',MG,GIVEN,'1. "Cancel the task" without a reason, then with one.\n2. Ayesha tries to start it.','1: refused without a reason. 2: closed; refused.',prio='high',auto=['TaskTests.FR_HRM_TFA_16_the_api_refuses_moves_outside_the_table_asks_reasons_and_serialises_parallel_moves'])
c(F,t(23),'A person leaves',HR,'Ayesha leaves; an open task of hers exists.','1. After the last day open the task.','It is marked "needs a new assignee".',auto=['TaskJobTests.FR_HRM_TFA_23_an_assignee_who_leaves_has_open_tasks_flagged_for_reassignment'])
c(F,t(18)+', '+t(50),'Reminders',HR,'Reminder hours are set; a task is not accepted.','1. Wait past the hours.','One reminder to the employee, later one to the manager; none during leave.',auto=['TaskNoticeTests.FR_HRM_TFA_18_reminders_and_escalations_go_once_after_the_set_hours_and_unset_hours_send_none_but_the_overdue_notice','TaskNoticeTests.FR_HRM_NTF_10_a_reminder_waits_while_the_assignee_is_on_approved_leave_and_goes_on_the_next_run_after_it'])
c(F,t(55),'A report by department',MG,'Tasks in several states.','1. People > Task reports, "Assignment and completion", group by Department.','Counts and rates; every measure is explained. No internal numbers.',prio='high',auto=['TaskInsightTests.FR_HRM_TFA_55_the_reports_count_what_the_scope_holds_and_a_person_is_named_only_to_the_reporting_line'])
c(F,t(57),'Who reads whose activity',EM+' and '+MG,'Tasks of Ayesha and Bilal.','1. Ayesha asks for Bilal\'s activity by address.\n2. Hamza asks for Ayesha\'s.','1: refused. 2: shown.','server','access','critical',['TaskInsightTests.FR_HRM_TFA_57_a_person_reads_their_own_activity_the_reporting_line_reads_the_team_and_nobody_else_reads_anyone'])
c(F,t(52),'The map counts, not people',MG,'Events with positions exist.','1. People > Task map.','Counts by place and result. No names.',auto=['tasks.test.tsx :: shows counts by result and place, never a person, and offers single points only with the extra right'])
c(F,t(54),'Senior-management map is off',HR,B,'1. Open the map as a senior-management view.','"The company has not switched it on."',area='access',auto=['tasks.test.tsx :: explains a switched-off senior-management map, and is denied without a map right'])

GAPS = {
    'FR-HRM-TFA-01': '', 'FR-HRM-TFA-02': '', 'FR-HRM-TFA-03': 'No start date or project (D6); due date needed and not said (D3, D14).', 'FR-HRM-TFA-07': 'Type rules not taken over on the page (D2).',
    'FR-HRM-TFA-08': 'No repeating tasks, templates only for HR (D9).', 'FR-HRM-TFA-09': '', 'FR-HRM-TFA-10': 'Page breaks with leave or rest days (D1).', 'FR-HRM-TFA-11': '', 'FR-HRM-TFA-12': '', 'FR-HRM-TFA-13': 'Reviewer told late (D15).',
    'FR-HRM-TFA-14': '', 'FR-HRM-TFA-16': '', 'FR-HRM-TFA-17': 'No names in the history (D4).', 'FR-HRM-TFA-18': '', 'FR-HRM-TFA-19': 'Wording (D13).', 'FR-HRM-TFA-21': '', 'FR-HRM-TFA-23': 'Settlement not held (D11).',
    'FR-HRM-TFA-24': '', 'FR-HRM-TFA-25': '', 'FR-HRM-TFA-26': '', 'FR-HRM-TFA-27': '', 'FR-HRM-TFA-30': '', 'FR-HRM-TFA-34': 'Not tried on a phone.', 'FR-HRM-TFA-36': '', 'FR-HRM-TFA-45': 'Numbers without names (D18).',
    'FR-HRM-TFA-48': 'No photos on the phone for the reviewer (D12).', 'FR-HRM-TFA-50': '', 'FR-HRM-TFA-52': '', 'FR-HRM-TFA-53': '', 'FR-HRM-TFA-54': '', 'FR-HRM-TFA-55': 'Internal number column (D5); no months (D8).', 'FR-HRM-TFA-57': '',
    'FR-HRM-TFA-64': '', 'FR-HRM-TFA-66': '', 'FR-HRM-TFA-67': '', 'FR-HRM-TFA-68': '', 'FR-HRM-MOB-90': 'Not tried on a phone.',
}
EXPECTED_FAIL = {
    'Warning for leave': 'D1', 'The type rules come with the task': 'D2', 'A task without a due date': 'D3', 'The history says who': 'D4', 'A report by department': 'D5, D8', 'A manager starts from a template': 'D9',
    'A task that repeats every week': 'D9', 'The count is written correctly': 'D13', 'A due date in the past': 'D14', 'Names in the lists': 'D18',
}
HOWTO = [
    ('p', 'An automatic test often checks the rule on the server only. It does not replace the case: difference D2 passes every automatic test.'),
    ('h', 'How to carry out a case'),
    ('p', '1. Build the test company as in "Base data". The licence must include field tasks.'),
    ('p', '2. Every case starts from the base data, plus what its own preparation says.'),
    ('p', '3. Fill in the six yellow columns. "Server" cases need a technical tester; {words in braces} are ids from the test company. "Phone" cases need a test phone with the app.'),
    ('p', '4. If you find a fault that shows data to the wrong person, do not write it into this file. Tell the coordinator directly.'),
    ('p', 'More task cases: phone SSP-140 to SSP-143; reports RPT-060 to RPT-065; field duty ATT-216 to ATT-220.'),
    ('h', 'Base data'),
    ('t', ['Employee number', 'Name', 'Role in the program', 'Unit', 'Line manager'], [
        ['E-101', 'Sana', 'HR administrator and employee', 'Human resources', 'none'], ['E-103', 'Hamza Khan', 'Line manager and employee', 'Production', 'none'], ['E-104', 'Ayesha Malik', 'Employee', 'Production', 'Hamza'],
        ['E-105', 'Bilal Ahmed', 'Employee', 'Production', 'Hamza'], ['E-106', 'Nadia Iqbal', 'Employee', 'Production', 'Hamza'], ['E-107', 'Usman Raza', 'Employee', 'Sales', 'Rabia'], ['E-108', 'Zara Sheikh', 'Employee', 'Human resources', 'none']]),
]
