"""Test cases of the chapter "Performance, learning and planning". Make the files with: python3 docs/testing/tools/make_cases.py docs/testing/tools/source/performance.py"""
NAME, PREFIX = 'performance', 'PRF'
TITLE = 'Test cases: Performance, learning and planning'
CHAPTER = 'Release 1 functionality: Performance, learning and planning'
CASES = []


def c(function, reqs, title, role, prep, steps, expected, via='web', area='functional', prio='medium', auto=()):
    names = [r if r.startswith(('FR-', 'GHR')) else 'FR-HRM-' + r for r in reqs.replace(' ', '').split(',')]
    CASES.append((function, ', '.join(dict.fromkeys(names)), title, role, prep, steps, expected, via, area, prio, list(auto)))


B = 'Base data.'
PT, RT, AT, TT, PL = 'PerformanceTests.', 'ReviewTests.', 'AnonymityTests.', 'TalentTests.', 'PlanningTests.'
LT, TR, BT, FT, WT = 'LearningTests.', 'TrainingTests.', 'BondTests.', 'FormTests.', 'WorkContractTests.'
PU, RU, LU, TU, BU = 'PerformanceUnitTests.', 'ReviewUnitTests.', 'LearningUnitTests.', 'TrainingUnitTests.', 'BondUnitTests.'
WC, WG, WM = 'performance-cycles.test.tsx :: ', 'performance-goals.test.tsx :: ', 'performance-team.test.tsx :: '
WR, WF, WT2 = 'reviews.test.tsx :: ', 'forms.test.tsx :: ', 'talent.test.tsx :: '
WL, WA, WN, WB = 'learning.test.tsx :: ', 'learning-admin.test.tsx :: ', 'training.test.tsx :: ', 'training-bonds.test.tsx :: '

# 01 Review cycle and participants
F = '01 Review cycle and participants'
c(F, 'PRF-01', 'Set up and open an annual cycle', 'Sana (HR)', B + ' Form "Yearly appraisal" is published.', '1. People > Review cycles > "New cycle": Annual 2026, Annual, 1 January to 31 December 2026, the form, types Self, Manager, Peer. Give the five deadlines. Save. 2. "Generate". 3. "Open the cycle", confirm.',
  'The cycle is saved. 10 people are listed with their managers. After opening it stands at "Goal setting"; only name and deadlines can change.', prio='critical',
  auto=[PT + 'FR_HRM_PRF_01_a_cycle_needs_valid_phases_a_published_form_and_participants_and_moves_through_its_phases_to_closed', WC + 'asks for confirmation before it opens the cycle, then sends the row version'])
c(F, 'PRF-01', 'Deadlines in the wrong order', 'Sana (HR)', B, '1. New cycle. Put the manager review before the self review. Save.', 'The deadline is marked. Nothing is saved.', prio='medium',
  auto=[PU + 'FR_HRM_PRF_01_phases_need_all_five_deadlines_in_order_and_none_before_the_period_starts', WC + 'shows the server refusal beside the deadline it names and a general line'])
c(F, 'PRF-01', 'Participants by a rule', 'Sana (HR)', B, '1. In a draft cycle add the condition Unit = Production. Save. 2. "Preview". 3. "Generate" twice.', 'Preview shows only Production and writes nothing. The second "Generate" adds nobody.', prio='high',
  auto=[PT + 'FR_HRM_PRF_01_the_eligibility_rule_picks_the_people_of_the_unit_a_preview_writes_nothing_and_a_second_run_adds_nobody_twice'])
c(F, 'PRF-01', 'Leave a person out with a reason', 'Sana (HR)', B, '1. At a participant, "Leave out" without a reason. 2. With a reason. 3. "Generate".', 'Step 1 is refused. The person stands as left out and is not added again by the rule.',
  auto=[PT + 'FR_HRM_PRF_01_participants_can_be_added_and_left_out_with_a_reason_and_a_left_out_person_is_not_added_again_by_the_rule'])
c(F, 'PRF-01', 'A reminder on the deadline day', 'Sana (HR)', B + ' The goal-setting deadline is today.', '1. Administration > Background jobs, run the review reminders (or wait for the morning). 2. Read the messages of Bilal, who has no approved goal.', 'One message for the goal-setting deadline with the cycle and the date, in words a person understands.', via='web',
  auto=[PT + 'FR_HRM_PRF_01_a_phase_deadline_that_has_passed_reminds_each_person_once_and_a_person_with_an_approved_goal_is_not_reminded_to_set_goals', PU + 'FR_HRM_PRF_01_a_deadline_that_has_passed_is_due_once_and_only_while_the_cycle_is_open'])
c(F, 'PRF-01', 'People are told that they must act', 'Ayesha (employee), Bilal (peer)', B + ' HR opens the cycle, creates the reviews and asks Bilal to review Ayesha.', '1. Ayesha and Bilal read their messages.', 'Each has a message that a goal or a review is waiting, before its deadline.', prio='high')
c(F, 'PRF-01', 'Close a cycle', 'Sana (HR)', B + ' Some reviews are not signed off.', '1. "Close the cycle". Read the question. 2. Confirm. 3. Try to change a goal and to answer a review.', 'The question says how many reviews are not finished. After closing everything is read only.',
  auto=[PT + 'FR_HRM_PRF_01_closing_a_cycle_stops_edits_in_the_api_and_in_the_database', RT + 'FR_HRM_PRF_01_closing_the_cycle_stops_answers_and_assignments'])
c(F, 'PRF-01', 'Only HR changes cycles', 'Hamza (line manager)', B, '1. Look for "Review cycles" in the menu. 2. Type /performance/cycles.', 'No entry and no access.', area='access', prio='high', auto=[WC + 'offers no "New cycle" without the manage permission', RT + 'GHR_09_who_may_manage_and_read_reviews_follows_the_role_and_the_data_scope'])

# 02 Goals
F = '02 Goals and their approval'
c(F, 'PRF-02', 'Set a goal and have it approved', 'Ayesha, then Hamza', B + ' Cycle open.', '1. Ayesha: People > My goals > "Add goal": KPI, Reduce rejected pieces, weight 100, lower is better, target 5, start 10. 2. "Submit for approval". 3. Hamza: Approvals, open, "Approve".',
  'The goal waits, then stands as "Agreed". Ayesha gets a message.', prio='critical', auto=[PT + 'FR_HRM_PRF_02_an_employee_sets_a_goal_the_line_manager_approves_it_and_the_person_is_marked_goals_set', WG + 'edits a draft with the row version it read and submits it for approval'])
c(F, 'PRF-02', 'The approver sees what they approve', 'Hamza (line manager)', B + ' A goal waits.', '1. Approvals, open the request.', 'Weight, target, start figure and due date stand beside the title, without another click.', prio='medium')
c(F, 'PRF-02', 'A rejected goal', 'Hamza (line manager)', B + ' A goal waits.', '1. "Reject" with a comment. 2. Ayesha changes and submits again.', 'The goal is a draft again and can be asked again.', auto=[PT + 'FR_HRM_PRF_02_a_rejected_goal_goes_back_to_draft_and_can_be_changed_and_asked_again'])
c(F, 'PRF-02', 'Bad weight and target', 'Ayesha (employee)', B, '1. New goal with weight 150. 2. Lower is better without a start figure. 3. Target "ten".', 'Each field is marked. Nothing is saved.', auto=[PT + 'FR_HRM_PRF_02_goal_checks_refuse_a_bad_weight_framework_or_target', WG + 'asks for the starting figure when lower is better'])
c(F, 'PRF-02', 'Change an agreed goal', 'Ayesha and Hamza', B + ' An agreed goal.', '1. "New version", change the target, send. 2. Hamza approves.', 'The old version stays in force until the new one is approved; then it is marked replaced.', prio='high', auto=[PT + 'FR_HRM_PRF_02_an_edit_after_approval_is_a_new_version_that_needs_approval_and_the_old_one_stays_in_force_until_then'])
c(F, 'PRF-02', 'A manager sets a goal for a team member', 'Hamza (line manager)', B, '1. Team goals > "Add goal for a team member", Bilal.', 'The goal stands under Bilal.', auto=[WM + 'adds a goal for a team member chosen among the cycle participants, sending that person as the owner'])
c(F, 'PRF-02, GHR-02', 'Goals of another team stay closed', 'Rabia (line manager)', B + ' Ayesha has goals.', '1. Team goals and Goal tree. 2. Open the address of a goal of Ayesha.', 'Nothing of Ayesha is shown.', area='access', prio='critical', auto=[PT + 'GHR_09_a_person_manages_only_their_own_goals_a_manager_the_teams_and_HR_everyones_and_a_goal_needs_a_participant'])

# 03 Cascade
F = '03 Company goals, cascading and the goal tree'
c(F, 'PRF-02', 'Make a company goal', 'Sana (HR)', B + ' Cycle open, no goals.', '1. People > My goals or Goal tree: add a goal of the company.', 'A level "Company" or "Unit" can be chosen and the goal stands at the top of the tree.', prio='high',
  auto=[PT + 'FR_HRM_PRF_02_a_cascade_names_people_of_the_cycle_or_units_only_and_a_goal_cannot_sit_below_itself'])
c(F, 'PRF-02', 'Split a goal among the team', 'Hamza (line manager)', B + ' Hamza has an agreed goal of weight 100.', '1. Goal tree > "Cascade": Ayesha 60, Bilal 40. Save. 2. Try 60 and 30.', 'Save works only when the weights add up to the parent weight.', prio='high',
  auto=[PT + 'FR_HRM_PRF_02_the_weights_of_sub_goals_must_add_up_to_the_weight_of_the_parent_or_the_save_is_refused', PU + 'FR_HRM_PRF_02_the_weights_of_sub_goals_must_add_up_exactly_to_the_weight_of_the_goal_above', WM + 'keeps Save disabled until the sub-goal weights add up to exactly the parent weight, counted without float error'])
c(F, 'PRF-02', 'The tree shows only what one may see', 'Ayesha (employee)', B + ' A cascade exists.', '1. Goal tree.', 'Own goals only.', area='access', prio='high', auto=[PT + 'GHR_09_a_person_manages_only_their_own_goals_a_manager_the_teams_and_HR_everyones_and_a_goal_needs_a_participant'])
# 04 Progress
F = '04 Progress and evidence'
c(F, 'PRF-02', 'Record a figure with proof', 'Ayesha (employee)', B + ' Agreed goal, lower is better, start 10, target 5.', '1. Open the goal > "Record progress": 7.5, a comment. 2. Again: 6, add a PDF. 3. Read "Progress history".', '50 %, then 80 %. The history shows each figure (7.5 and 6), the comment and the file.', prio='high',
  auto=[PT + 'FR_HRM_PRF_02_progress_is_computed_in_decimal_from_the_target_and_kept_as_an_append_only_history', PU + 'FR_HRM_PRF_02_progress_for_lower_is_better_runs_from_the_starting_figure_to_the_target_and_is_exact_in_decimal', WG + 'takes the actual figure for a numeric target, with a comment and an uploaded evidence file'])
c(F, 'PRF-02', 'A figure typed with a comma', 'Ayesha (employee)', B, '1. "Record progress": 7,5.', '"Enter the figure as a number." Nothing is saved.', auto=[WG + 'shows why a progress entry was refused', PU + 'FR_HRM_PRF_02_a_number_may_arrive_as_text_and_goal_text_is_checked'])
c(F, 'PRF-02, GHR-02', 'Nobody else records progress', 'Bilal (employee)', B + ' A goal of Ayesha.', '1. Send POST /api/hrm/performance/goals/{id}/progress for it.', 'Refused.', via='server', area='access', prio='high',
  auto=[PT + 'FR_HRM_PRF_02_progress_is_recorded_by_the_owner_the_manager_or_HR_inside_their_scope_with_evidence_files_of_the_goal_only'])

# 05 Forms
F = '05 Appraisal forms'
c(F, 'PRF-03', 'Make and publish a form', 'Sana (HR)', B, '1. People > Forms and reviews > "Make form" (purpose Appraisal). 2. Add a scale 1 to 5, a section for employee and manager, two competencies (must be answered, weights 2 and 1), a comment. 3. "Preview" as Employee and Manager. 4. "Save and publish".',
  'The preview shows the sections of the role. The version is published and cannot be changed.', prio='critical', auto=[WF + 'saves and publishes a draft with the blocks in order, and shows the server message beside a broken block', WF + 'previews the form as each role, asking the server for that role'])
c(F, 'PRF-03', 'A new version keeps old answers', 'Sana (HR)', B + ' Answers exist on version 1.', '1. "Start a new version", change a question, publish. 2. Open an old answer.', 'The old answer still shows version 1.', auto=[FT + 'FR_HRM_PRF_03_a_published_version_never_changes_and_an_edit_makes_version_2_while_old_responses_keep_version_1'])
c(F, 'PRF-03', 'A broken form is not published', 'Sana (HR)', B, '1. Publish an empty form. 2. A rating without a scale.', 'Refused with the reason beside the block.', auto=[FT + 'FR_HRM_PRF_03_a_schema_with_a_broken_block_is_refused_and_an_empty_one_is_not_published'])
c(F, 'PRF-03', 'Only HR designs forms', 'Hamza (line manager)', B, '1. People > Forms and reviews.', 'Only the own reviews, no "Make form".', area='access', auto=[WF + 'gives an employee only their reviews and no forms part, and a person without rights the denied state'])
c(F, 'PRF-03', 'Send a custom or goal-review form', 'Sana (HR)', B + ' A published form of purpose "Custom".', '1. Look for a way to send it to a person.', 'The form can be sent to people who then fill it in.', prio='low')

# 06 Who reviews
F = '06 Who reviews'
c(F, 'PRF-04', 'Create the reviews of a cycle', 'Sana (HR)', B + ' Cycle with Self, Manager, Peer.', '1. People > Reviews > "Team reviews" > "Create the self, manager and skip-level reviews". 2. Press it again.', '10 self reviews and 5 manager reviews. The second time adds nothing.', prio='critical',
  auto=[RT + 'FR_HRM_PRF_04_self_manager_and_skip_level_reviews_are_made_for_every_participant_once_and_only_for_the_types_of_the_cycle'])
c(F, 'PRF-04', 'An employee proposes a peer', 'Ayesha (employee)', B, '1. Reviews > My review > "Propose peers": type the name of Bilal. 2. "Propose peer". 3. Hamza approves.', 'Bilal is found and proposed; after approval Bilal is asked.', prio='high',
  auto=[RT + 'FR_HRM_PRF_04_the_employee_proposes_peers_the_manager_approves_and_nobody_decides_their_own_proposal', WR + 'lets the person reviewed propose peers through the employee picker, as peers only'])
c(F, 'PRF-04', 'HR asks peers directly', 'Sana (HR)', B, '1. Open the review of Ayesha. "Add reviewer": Peer review, Bilal, Nadia, Kiran.', 'The page shows "3 invited" without names.', prio='high', auto=[WR + 'lets HR add a reviewer of a chosen type', WR + 'lists named reviewers but only counts for an anonymous kind, and never asks who a peer is'])
c(F, 'PRF-04', 'Somebody without a manager', 'Sana (HR)', B + ' Hamza has no line manager.', '1. "Ask for sign-off" for Hamza. 2. Add Rabia as manager reviewer.', 'Step 1: refused, nothing to sign off. Step 2: Rabia is asked.')
c(F, 'PRF-04', 'Decline a peer review', 'Bilal (employee)', B + ' Bilal is asked as a peer.', '1. Open it, "Decline" with a reason.', 'It does not count. A manager review cannot be declined.', auto=[RT + 'FR_HRM_PRF_04_a_reviewer_may_decline_a_peer_review_and_a_declined_or_cancelled_review_never_counts', WR + 'offers no decline for a manager review'])
c(F, 'PRF-04, GHR-02', "Another team's reviews", 'Rabia (line manager)', B, '1. Ask the server for the reviewers and results of Ayesha.', 'Not found.', via='server', area='access', prio='critical', auto=[RT + 'GHR_09_who_may_manage_and_read_reviews_follows_the_role_and_the_data_scope'])

# 07 Giving a review
F = '07 Giving a review'
c(F, 'PRF-03, PRF-04', 'Open the review form from the list', 'Hamza (line manager)', B + ' The form has competencies. A new sign-in, the Forms page not visited.', '1. People > Reviews. 2. "Open" at Ayesha.', 'The form opens with its questions.', prio='critical',
  auto=[WR + 'lists the reviews with their state and opens an answerable one on the rate page'])
c(F, 'PRF-03, PRF-04', 'Save a draft and submit', 'Hamza (line manager)', B + ' The form is open (today: open "Forms and reviews" first).', '1. Rate 4 and 3, write a comment, "Save draft". 2. Leave and return. 3. "Submit review".', 'The draft is kept. After submitting it cannot be changed. Weighted score 3.6667.', prio='critical',
  auto=[WR + 'submits after saving', RT + 'FR_HRM_PRF_04_a_rater_answers_through_their_own_inbox_with_the_sections_of_their_role_and_cannot_change_a_submitted_review', FT + 'FR_HRM_PRF_03_mandatory_and_range_checks_block_submit_and_the_weighted_score_matches_a_hand_computation'])
c(F, 'PRF-03', 'A required question left empty', 'Ayesha (employee)', B, '1. Submit the self review without rating a required competency.', 'The question is marked; nothing is sent.', auto=[WR + "saves and then submits, and shows the server's field error beside the answer without submitting"])
c(F, 'PRF-04', 'Leave a half-written review', 'Hamza (line manager)', B, '1. Type a long comment, click another menu entry without saving.', 'The program warns before the text is lost, or keeps it.', prio='medium')
c(F, 'PRF-02, PRF-03', 'The goals stand beside the form', 'Hamza (line manager)', B + ' Ayesha has agreed goals.', '1. Open the manager review of Ayesha.', "Ayesha's goals and progress are shown or one click away on the page.", prio='low')
c(F, 'PRF-04', 'A manager never sees the employee sections of another', 'Ayesha (employee)', B, '1. Before sign-off, open the manager review of yourself.', 'Refused; only the own self review.', area='access', prio='critical', auto=[FT + 'GHR_02_an_employee_never_sees_or_answers_a_manager_section_and_cannot_read_the_managers_answers_before_sign_off'])

# 08 Anonymity
F = '08 Anonymous peer and 360 reviews'
c(F, 'PRF-04', 'Set the smallest number of answers', 'Tariq (administrator)', B, '1. Administration > Settings: smallest number of peer answers = 2.', 'Saved.', prio='critical', auto=[RU + 'FR_HRM_PRF_09_the_completed_event_the_minimum_setting_and_every_error_text_are_declared'])
c(F, 'PRF-04', 'Fewer answers than the number', 'Sana (HR), Hamza', B + ' Setting 2. Two peers asked, one answered.', '1. Open the results of the person, also after sign-off as the person.', 'Nothing of the peers is shown, neither scores nor comments.', prio='critical', area='access',
  auto=[AT + 'FR_HRM_PRF_04_below_the_minimum_nothing_of_the_peers_is_shown_to_anyone_and_the_group_reappears_only_when_enough_are_left', RU + 'FR_HRM_PRF_04_anonymous_answers_need_the_minimum_and_never_fewer_than_two_people', WR + 'FR-HRM-PRF-04 a withheld anonymous group shows only the withheld notice, never a figure or a comment'])
c(F, 'PRF-04', 'Enough answers', 'Sana (HR)', B + ' Both peers answered.', '1. Open the results.', 'Average, figures per question and comments without names.', prio='high', auto=[WR + 'FR-HRM-PRF-04 a shown anonymous group has the average, the figures by question and the comments with no name', RU + 'FR_HRM_PRF_04_the_combined_result_averages_in_decimal_counts_choices_and_keeps_comments_without_names_or_order'])
c(F, 'PRF-04', 'The setting is left empty', 'Sana (HR)', B + ' The number is not set.', '1. Set up a cycle with Peer. 2. Read the page where peers are asked.', 'HR is told that no peer result will ever be shown; no page says "at least 0".', prio='high', auto=[AT + 'FR_HRM_PRF_04_a_group_that_shrinks_to_one_respondent_is_withheld_again_and_an_unset_minimum_never_shows_a_peer_result'])
c(F, 'PRF-04, GHR-02', 'Nobody learns who rated', 'Sana, Hamza, Ayesha, Tariq', B + ' Bilal has rated Ayesha.', '1. Look at every page, export, audit log and error message about Ayesha.', 'Bilal is named nowhere.', area='access', prio='critical', auto=[AT + 'FR_HRM_PRF_04_no_route_export_audit_entry_or_error_names_a_rater_to_anyone_who_did_not_rate', WR + "says clearly that an anonymous review never shows the rater\\'s name, and offers to decline only a peer review"])

# 09 Results and sign-off
F = '09 Results, sign-off and acknowledgement'
c(F, 'PRF-04', 'HR and the manager read the answers before sign-off', 'Hamza, Sana', B + ' Self and manager review submitted.', '1. Open the review of Ayesha.', 'Both see the self and the manager answers and the score.', prio='critical',
  auto=[RT + 'FR_HRM_PRF_09_sign_off_by_hr_gives_the_final_score_by_the_forms_weights_locks_every_answer_and_raises_the_event_once'])
c(F, 'PRF-09', 'Ask for and give the final sign-off', 'Hamza, then Sana', B, '1. Hamza: "Ask for sign-off". 2. Sana: Approvals, "Take this request", "Approve".', 'Final score and rating are fixed, all answers locked, Ayesha is told.', prio='critical',
  auto=[WR + 'asks for sign-off and shows that it waits for HR when the answer is 202', RT + 'FR_HRM_PRF_09_sign_off_by_hr_gives_the_final_score_by_the_forms_weights_locks_every_answer_and_raises_the_event_once', RU + 'FR_HRM_PRF_09_the_final_rating_is_the_score_rounded_to_the_forms_scale'])
c(F, 'PRF-09', 'Reject a sign-off', 'Sana (HR)', B + ' A sign-off waits.', '1. "Reject" with a comment. 2. Hamza corrects and asks again.', 'The second request is possible.', auto=[RT + 'FR_HRM_PRF_09_a_rejected_sign_off_can_be_corrected_and_asked_again'])
c(F, 'PRF-09', 'Nobody signs off the own review', 'Sana (HR)', B + ' The review of Sana waits.', '1. Sana looks for it in the approvals and sends the approval to the server.', 'Not offered; refused.', area='access', prio='critical', auto=[RU + 'FR_XM_32_the_sign_off_route_ends_with_hr_and_follows_the_person_reviewed_so_they_never_decide_it'])
c(F, 'PRF-04', 'The person reads the released result', 'Ayesha (employee)', B + ' Signed off. A new sign-in.', '1. Reviews > "My review in Annual 2026".', 'Final rating, score and the named answers are shown.', prio='critical', auto=[WR + 'shows a named group\\\'s answers read only with each reviewer\\\'s score, and the final result'])
c(F, 'PRF-04', 'Nothing before release', 'Ayesha (employee)', B + ' Not yet signed off.', '1. Open the own review.', '"Your review is not released yet".', area='access', prio='critical', auto=[WR + 'tells the person reviewed that the review is not released yet'])
c(F, 'PRF-09', 'Acknowledge', 'Ayesha (employee)', B + ' Signed off.', '1. "Acknowledge" with a comment.', 'The acknowledgement and date are kept.', auto=[WR + 'acknowledges a signed-off review with an optional comment'])

# 10 Outcomes
F = '10 Outcome suggestions'
c(F, 'PRF-09', 'Set bands and read the suggestions', 'Sana (HR)', B + ' Signed-off reviews.', '1. Reviews > "Outcomes". "Add a band": 4 to 5 increment, 0 to 3.99 none. "Save bands".', 'Each person gets a suggestion and "eligible"; no pay changes.', prio='high',
  auto=[RT + 'FR_HRM_PRF_09_outcome_suggestions_come_from_the_customers_bands_with_eligibility_and_the_cycle_without_bands_suggests_nothing', RU + 'FR_HRM_PRF_09_outcome_bands_are_the_customers_data_checked_for_overlap_and_a_score_without_a_band_suggests_nothing', WR + "lists the suggestions with the person\\'s name, says they are suggestions only and edits the bands"])
c(F, 'PRF-09', 'Suggestions feed a round of raises', 'Sana (HR)', B + ' Bands set.', '1. Payroll > Increments: set up a round linked to the review cycle.', 'The cycle can be chosen and the suggestion shows at each person.', prio='high')
c(F, 'PRF-09', 'Only HR reads outcomes', 'Hamza (line manager)', B, '1. Reviews: the tab "Outcomes".', 'Not offered; 403 from the server.', area='access', auto=[WR + 'offers no editor to someone who may only read, and denies a person without the outcomes permission'])

# 11 Calibration and 9-box
F = '11 Calibration and 9-box'
c(F, 'PRF-05', 'See the distribution and propose a change', 'Sana (HR), Omar', B + ' Ayesha signed off with rating 4.', '1. People > Calibration and 9-box. 2. "Propose a change": 3, reason. 3. Omar approves.', 'The spread by unit and manager is shown. After approval the spread shows 3; the old rating stays in the review.', prio='high',
  auto=[TT + 'FR_HRM_PRF_05_a_calibration_is_a_new_row_that_waits_for_hr_and_the_reviews_own_rating_is_never_changed', WT2 + 'shows the spread against the guideline, the waiting change and the grid'])
c(F, 'PRF-05', 'The approved rating counts everywhere', 'Ayesha, Sana', B + ' The change to 3 is approved.', '1. Ayesha opens the result. 2. Sana opens "Outcomes".', 'Both show 3.', prio='high')
c(F, 'PRF-05', 'The approver sees old, new and reason', 'Omar (HR)', B + ' A change waits.', '1. Approvals, open the request.', 'Old rating, new rating and reason are shown there.')
c(F, 'PRF-05', 'Nobody changes the own rating', 'Sana (HR)', B, '1. Propose a change of your own rating. 2. Omar rejects another proposal.', 'Step 1 refused. A rejected proposal changes nothing.', area='access', prio='critical', auto=[TT + 'FR_HRM_PRF_05_FR_XM_32_a_rejected_calibration_changes_nothing_and_the_person_calibrated_never_decides'])
c(F, 'PRF-06', 'Set the rules and place people', 'Sana (HR)', B + ' Signed-off reviews.', '1. "9-box grid" > "9-box rules": Below 0, Meets 3, Above 4; potential Low, Medium, High. 2. "Place": potential High.', 'Performance comes from the score; the person stands in the box.', prio='high',
  auto=[TT + 'FR_HRM_PRF_06_the_grid_works_out_performance_from_the_final_score_by_the_customers_bands_and_takes_manual_placements'])
c(F, 'PRF-06', 'The grid is HR only', 'Hamza (line manager)', B, '1. Ask the server for the talent grid.', 'Refused.', area='access', prio='high', via='server', auto=[WT2 + 'is denied without either permission and asks nothing'])

# 12 Feedback
F = '12 Feedback and recognition'
c(F, 'PRF-07', 'Give feedback to a colleague', 'Ayesha (employee)', B, '1. People > Feedback > "Give feedback": Bilal, Recognition, "Only the two of us", a text.', 'Bilal sees it under "Received". Nobody can change or delete it.', prio='high',
  auto=[TT + 'FR_HRM_PRF_07_feedback_is_read_by_giver_and_receiver_and_only_further_as_the_giver_chose', WT2 + 'lists what was received and offers to give'])
c(F, 'PRF-07', 'Private stays private', 'Hamza, Sana', B + ' Private feedback from Ayesha to Bilal.', '1. Open the feedback about Bilal.', 'Neither sees it.', area='access', prio='critical', auto=[TT + 'FR_HRM_PRF_07_feedback_is_read_by_giver_and_receiver_and_only_further_as_the_giver_chose'])
c(F, 'PRF-07', 'Not to oneself', 'Ayesha (employee)', B, '1. Give recognition to yourself (server).', 'Refused.', via='server', area='access')
c(F, 'PRF-07', 'The receiver is told', 'Bilal (employee)', B + ' Ayesha has given feedback.', '1. Read the messages.', 'A message says there is new feedback.', prio='low')

# 13 One-on-ones
F = '13 One-on-ones'
c(F, 'PRF-07', 'Plan a meeting with an agenda', 'Hamza, Ayesha', B, '1. People > One-on-ones > "Plan a one-on-one": Ayesha, a date, two agenda lines. 2. Ayesha adds an item.', 'Both see the meeting and each item with who added it.', prio='medium',
  auto=[TT + 'FR_HRM_PRF_07_a_one_on_one_is_planned_by_the_manager_of_a_direct_report_and_both_add_to_its_agenda', 'talent.spec.ts :: FR-HRM-PRF-07 a manager plans a one-on-one with a team member and gives them feedback'])
c(F, 'PRF-07', 'Only for own reports', 'Ayesha (employee)', B, '1. Plan a one-on-one with Bilal (server).', 'Refused: not your team.', via='server', area='access', prio='high', auto=[TT + 'FR_HRM_PRF_07_a_one_on_one_is_planned_by_the_manager_of_a_direct_report_and_both_add_to_its_agenda'])
# 14 Improvement plans
F = '14 Improvement plans'
c(F, 'PRF-08', 'Draft, start and record a result', 'Hamza, Sana', B, '1. Hamza: "Draft a plan" for Bilal, dates, reason; "Add an item". 2. Sana: "Start the plan". 3. Record a result and "Close or extend".', 'The plan is Draft, Active, then closed with an outcome. It cannot be closed while an objective is open.', prio='high',
  auto=[TT + 'FR_HRM_PRF_08_an_improvement_plan_is_drafted_by_the_manager_activated_by_hr_and_closed_only_when_every_objective_is_answered', WT2 + 'lets HR start a draft and shows the server\\\'s refusal in its words'])
c(F, 'PRF-08', 'A draft is not shown to the person', 'Nadia (employee)', B + ' A draft plan for Nadia.', '1. People > Improvement plans.', 'Nothing is shown.', area='access', prio='critical', auto=[TT + 'FR_HRM_PRF_08_an_improvement_plan_is_drafted_by_the_manager_activated_by_hr_and_closed_only_when_every_objective_is_answered'])
c(F, 'PRF-08', 'The person is told', 'Bilal (employee)', B + ' HR starts a plan.', '1. Read the messages.', 'A message says that a plan started.', prio='medium')

# 15 Courses and sessions
F = '15 Courses and sessions'
c(F, 'LND-01', 'Add a course', 'Sana (HR)', B, '1. People > Courses > "New course": Fire safety, classroom, 4 hours, cost 5000 PKR, certificate Fire warden, valid 12 months. Save.', 'The course is listed and stands in the catalogue.', prio='high',
  auto=[LT + 'FR_HRM_LND_01_the_catalogue_lists_courses_with_open_sessions_and_seats_and_a_planned_session_is_hidden_from_employees', WA + 'creates a course: checks first, then sends the code lists as arrays and the cost as an exact number'])
c(F, 'LND-01', 'Delete a course made by mistake', 'Sana (HR)', B + ' A course without sessions.', '1. Look for "Delete".', 'The course can be removed.', prio='low')
c(F, 'LND-02', 'Schedule and open a session', 'Sana (HR)', B, '1. People > Training sessions > "New session": Fire safety, 12 January 2027 09:30 to 13:30, Hall A, 1 seat. Save. 2. "Open".', 'Status "Open for enrolment"; it stands in the catalogue.', prio='high',
  auto=['learning.spec.ts :: FR-HRM-LND-01 FR-HRM-LND-02 HR makes a course, schedules a session and opens it for enrolment', WA + 'opens a planned session with its row version'])
c(F, 'LND-02', 'Cancel a session', 'Sana (HR)', B + ' People enrolled.', '1. "Cancel session" with a reason.', 'Everyone enrolled or waiting is told.', auto=[LT + 'FR_HRM_LND_02_cancelling_a_session_withdraws_everyone_tells_each_person_and_a_waiting_approval_no_longer_blocks_anyone', WA + 'asks for a reason before it cancels and warns that everyone is told'])
c(F, 'LND-02', 'Employees cannot schedule', 'Ayesha (employee)', B, '1. Training sessions. 2. Send a new session to the server.', 'No button; refused.', area='access', prio='high', auto=[LT + 'GHR_09_an_employee_cannot_schedule_open_or_cancel_sessions_and_a_session_needs_a_valid_period_and_capacity'])

# 16 Enrolment
F = '16 Enrolment, approval and waitlist'
c(F, 'LND-02', 'Ask for a seat', 'Ayesha, then Hamza', B + ' Open session, 1 seat.', '1. Course catalogue > "Enrol" > "Ask for a seat". 2. Hamza approves.', 'The request shows cost and budget. After approval Ayesha has the seat and is told.', prio='critical',
  auto=[LT + 'FR_HRM_LND_02_capacity_3_with_5_approved_gives_2_on_the_waitlist_and_a_withdrawal_promotes_the_first_and_tells_them', WL + 'shows the check (cost, budget) and sends the request; the confirmation says it waits for approval and points to My learning'])
c(F, 'LND-02', 'A full session and the waitlist', 'Bilal, then Ayesha', B + ' Ayesha holds the only seat.', '1. Bilal asks, Hamza approves. 2. Ayesha: "Withdraw".', 'Bilal is waitlisted, then gets the seat and is told.', prio='high', auto=[LU + 'FR_HRM_LND_02_capacity_10_with_12_requests_leaves_2_on_the_waitlist_in_the_order_they_joined'])
c(F, 'LND-02', 'Four approvals at the same moment', 'Ayesha, Bilal, Nadia, Usman, Hamza', B + ' One seat; four requests wait.', '1. Approve all four at once. Repeat 3 times.', 'Exactly one person holds the seat, three wait.', via='server', area='concurrency', prio='high')
c(F, 'LND-02', 'Over the training budget', 'Nadia, Hamza, Sana', B + ' Budget per unit 6000; 10000 already committed.', '1. Nadia asks for the session. 2. Hamza approves. 3. Sana approves.', 'The page warns; an HR step is added after the manager.', prio='high',
  auto=[LT + 'FR_HRM_LND_02_an_enrolment_over_the_units_budget_is_flagged_and_goes_to_the_hr_step_after_the_manager_while_other_units_are_not_counted', WL + 'warns about the over-budget case ("needs HR approval") and about the waitlist'])
c(F, 'LND-02', 'A missing prerequisite', 'Ayesha (employee)', B + ' Course "Advanced fire" needs SAFE.', '1. Ask for a seat.', 'Refused; the missing course is named.', auto=[LT + 'FR_HRM_LND_02_a_missing_prerequisite_refuses_the_enrolment_and_a_completed_external_record_satisfies_it'])
c(F, 'LND-02', 'Nominate a team member who has no training yet', 'Hamza (line manager)', B + ' Usman has no enrolment and no record.', '1. Try to nominate Usman for a session (Team learning, catalogue, session).', 'Usman can be chosen and nominated.', prio='high',
  auto=[WA + 'nominates a person: picks an open session that has not begun, runs the check for that person and requests the seat for them', 'learning.spec.ts :: FR-HRM-LND-02 FR-XM-32 a colleague nominates a report from the catalogue; the manager approves it in the inbox and the roster shows the person'])
c(F, 'LND-02', 'Nobody approves the own request', 'Hamza (line manager)', B, '1. Hamza asks for a seat for himself. 2. Look in his approvals.', 'Not offered to him; it goes to HR.', area='access', prio='critical', auto=[LT + 'GHR_09_FR_XM_32_a_manager_nominates_a_report_and_records_who_nominated_nobody_approves_their_own_enrolment_and_the_scope_holds'])
c(F, 'LND-02', 'Roster of others stays closed', 'Bilal (employee)', B + ' Session with several people.', '1. Read the roster of the session (server).', 'Only the own line.', via='server', area='access', prio='high')
# 17 Results and record
F = '17 Results, learning record and certifications'
c(F, 'LND-03', 'Record the results of a session', 'Sana (HR)', B + ' The session has begun; two seats.', '1. Open the session. Nadia: Passed, 90, score 85. Usman: Did not come. "Save results".', 'The session is Completed; Nadia gets a learning record, Usman none.', prio='critical',
  auto=[LT + 'FR_HRM_LND_03_results_write_append_only_learning_records_with_a_certificate_and_a_correction_is_a_new_row', LU + 'FR_HRM_LND_03_every_outcome_gives_the_status_of_the_enrolment_and_only_a_person_who_came_has_a_record', WA + 'records a result for every person who holds a seat, in one request, once the session has begun'])
c(F, 'LND-03', 'Feedback about the course', 'Sana (HR) or Nadia', B, '1. Enter what the participant thought of the course.', 'A field for feedback is kept in the record.', prio='medium')
c(F, 'LND-03', 'Add an outside certificate', 'Sana (HR)', B + ' Nadia has a record.', '1. Team learning > Nadia > "Add external learning" with a file.', 'The record stands with its certificate.', auto=[WL + 'adds external learning: checks first, then sends the person, the outcome and the uploaded certificate', LT + 'FR_HRM_LND_03_an_external_record_needs_a_title_a_past_date_and_a_known_file_and_the_permission_is_inside_the_scope'])
c(F, 'LND-03', 'Add a certificate for somebody with no training yet', 'Sana (HR)', B + ' Zara has no enrolment or record.', '1. Look for Zara to add an outside certificate.', 'HR can open the learning page of any employee.', prio='medium')
c(F, 'LND-03', 'Correct a wrong record', 'Sana (HR)', B, '1. "Correct" on a record, change the date, save.', 'The old row is struck through and stays; the correction stands.', auto=[WL + 'corrects a record with the whole corrected record'])
c(F, 'LND-03, GHR-02', 'Another person\'s record', 'Bilal (employee)', B, '1. Open /learning/my?employmentId= of Nadia.', 'Not found.', area='access', prio='critical', auto=[LT + 'FR_HRM_LND_03_an_external_record_needs_a_title_a_past_date_and_a_known_file_and_the_permission_is_inside_the_scope'])
c(F, 'LND-05', 'A certificate expires', 'Nadia, Sana', B + ' Nadia passed a course valid 12 months.', '1. My learning > "My certifications". 2. Required training > "Certifications".', 'Expiry one year later, state "Valid", a link to the renewal course.', prio='high',
  auto=[TR + 'S150b_FR_HRM_LND_05_certifications_show_their_expiry_state_a_renewal_replaces_the_old_one_and_reminders_go_once_per_stage', TU + 'FR_HRM_LND_05_a_passed_course_that_awards_a_certification_expires_after_its_stated_validity_and_nothing_else_does', WN + 'shows the state, days left, expiry and the renewal course'])
c(F, 'LND-05', 'The name of the certificate', 'Nadia (employee)', B + ' Course "Fire safety" awards "Fire warden".', '1. "My certifications".', 'The certificate "Fire warden" is named.', prio='low')
# 18 Mandatory training
F = '18 Mandatory training'
c(F, 'LND-04', 'A rule for everybody', 'Sana (HR)', B, '1. Required training > "Rules": Fire safety, due within 30 days, everyone. Save. 2. Tab "Required training".', 'One line per person with due date and "Due"; a person who already passed is "Completed".', prio='high',
  auto=[TR + 'S150b_FR_HRM_LND_04_a_rule_makes_an_item_for_each_person_it_matches_with_the_due_date_from_the_rule_start_and_a_new_joiner_gets_one_from_the_daily_job', WN + 'validates the form, then creates a rule with the typed numbers'])
c(F, 'LND-04', 'Reminders', 'Ayesha, Hamza, Sana', B + ' Rule with items due today.', '1. Run the training job (Background jobs). 2. Read the messages.', 'Employee and manager are told the course and date; HR once when overdue.',
  auto=[TR + 'S150b_FR_HRM_LND_04_reminders_go_before_and_on_the_due_date_HR_is_told_once_when_it_is_overdue_and_a_met_item_is_left_alone', TU + 'FR_HRM_LND_04_reminder_stages_go_before_on_and_after_the_due_date_once_each_and_a_late_item_gets_the_nearest_stage'])
c(F, 'LND-04', 'Waive an item', 'Sana (HR)', B, '1. "Waive" at a person without a reason, then with one. 2. Try your own.', 'A reason is needed. The own item cannot be waived.', area='access', prio='high', auto=[TR + 'S150b_FR_HRM_LND_04_HR_waives_an_item_with_a_reason_never_its_own_and_switching_a_rule_off_waives_what_is_open', WN + 'FR-XM-32 the waive dialog needs a reason, then sends it; the server refusal of an own requirement is shown'])
c(F, 'LND-04', 'Compliance report with a renewal', 'Sana (HR)', B + ' Production: 5 people; Nadia has passed, her renewal is due in a year; the others are due.', '1. Required training > "Reports" > compliance by unit.', 'Nadia counts once, as compliant: 1 of 5.', prio='high',
  auto=[TR + 'S150b_FR_HRM_LND_04_the_compliance_report_counts_the_rows_the_list_shows_by_unit_and_a_manager_sees_only_the_team', TU + 'FR_HRM_LND_04_the_compliance_share_counts_completed_over_completed_plus_open_and_waived_items_do_not_count'])
c(F, 'LND-04, GHR-02', 'A manager sees only the team', 'Hamza (line manager)', B, '1. Required training.', 'Only the own reports.', area='access', prio='high', auto=[TR + 'S150b_FR_HRM_LND_04_the_compliance_report_counts_the_rows_the_list_shows_by_unit_and_a_manager_sees_only_the_team'])

# 19 Reports and budget
F = '19 Training reports and budget'
c(F, 'LND-04, LND-09', 'Hours, cost and budget against actual', 'Sana (HR)', B + ' Budget 6000; Production seats cost 10000.', '1. "Reports": hours and cost. 2. "Budget against actual".', 'Cost per unit, budget, remaining (negative in red or with a minus). A seat of a person who did not come counts.', prio='high',
  auto=[PL + 'FR_HRM_LND_09_the_training_cost_report_compares_the_customers_budget_with_the_cost_of_seats_by_unit_course_and_month', TR + 'S150b_FR_HRM_LND_04_the_hours_and_expiring_reports_group_by_unit_inside_the_callers_scope', WN + 'shows the three tables with money through the formatter, one line per currency'])
c(F, 'LND-04', 'Save a training report as a file', 'Sana (HR)', B, '1. Look for "Export" on the three training reports.', 'A file can be saved.', prio='low')
c(F, 'LND-09', 'Only HR reads costs', 'Hamza (line manager)', B, '1. Ask the server for the budget report.', 'Refused or limited to the own scope.', via='server', area='access')
c(F, 'LND-07', 'Courses suggested from gaps', 'Sana (HR)', B, '1. Look for suggestions from review results.', 'Courses are suggested for the weak points.', prio='low')

# 20 Bonds
F = '20 Training bonds'
c(F, 'LND-06', 'Enter a bond', 'Sana (HR)', B, '1. Required training > "Bonds" > "Add bond": E-105, 120000 PKR, pro rata, 1 July 2026 to 30 June 2027.', 'The bond is listed, "Active", and HR can read the amount.', prio='high',
  auto=[WB + 'checks the add form before asking the server, then resolves the employee number and sends exact decimals', BU + 'FR_HRM_LND_06_whole_months_count_from_the_first_day_to_the_last_day_inclusive'])
c(F, 'LND-06', 'What leaving would cost', 'Sana (HR)', B + ' An active bond.', '1. Open what would be recovered on 31 December 2026.', 'Amount for the months not served.', prio='high', auto=[BU + 'FR_HRM_LND_06_pro_rata_recovers_the_months_not_served_and_full_recovers_the_whole_amount', WB + 'shows what leaving on a chosen day would recover'])
c(F, 'LND-06', 'Recovery in the final settlement', 'Farah (payroll)', B + ' A leaver with a bond.', '1. Work out the final settlement.', 'A line "bond recovery"; the run closes the bond.', prio='high', auto=[BT + 'FR_HRM_LND_06_FR_XM_29_an_active_pro_rata_bond_shows_in_the_settlement_by_months_not_served_and_the_lock_closes_it_as_recovered'])
c(F, 'LND-06', 'Waive with a second person', 'Sana, Omar', B, '1. "Ask for waiver" with a reason. 2. Omar approves.', 'The approver sees the amount; the bond is waived and recovers nothing.', prio='high',
  auto=[BT + 'FR_HRM_LND_06_a_full_rule_bond_recovers_the_whole_amount_and_a_waived_bond_recovers_nothing_the_waiver_is_decided_by_somebody_else_FR_XM_32'])
c(F, 'LND-06, GHR-02', 'Amounts stay closed to others', 'Bilal, Hamza', B, '1. Ask the server for the bonds.', 'Refused.', via='server', area='access', prio='high', auto=[BT + 'FR_HRM_LND_06_GHR_06_FR_XM_32_only_holders_of_the_right_enter_bonds_amounts_need_the_salary_class_nobody_binds_themselves_and_input_is_checked', WB + 'GHR-06 shows the amount as hidden when the answer carries none, and a waiting waiver without an ask button'])

# 21 Headcount plans
F = '21 Headcount plans'
c(F, 'WFP-01', 'Draft and approve a plan', 'Sana, Omar', B + ' A position in Production.', '1. People > Headcount plans > "New plan": Production, Plan 2027, scenario Base, 2027. 2. "Edit lines": the position, 7. 3. Sana "Approve". 4. Omar "Approve".', 'The plan shows current people, planned and difference. Sana cannot approve her own draft; Omar can.', prio='high',
  auto=[PL + 'FR_HRM_WFP_01_a_headcount_plan_is_a_draft_with_scenarios_and_a_second_person_approves_it_and_supersedes_the_earlier_one', 'talent.spec.ts :: FR-HRM-WFP-01 FR-XM-32 a headcount plan is drafted by one person and approved by another'])
c(F, 'WFP-01', 'A line budget on a plan without a budget', 'Sana (HR)', B, '1. Add a line with budget 1200000 to a plan without its own budget.', 'The figure shows on the page, or the page asks for a currency.', prio='low')
c(F, 'WFP-01', 'Link a line to a vacancy request', 'Sana (HR)', B, '1. In "Edit lines" link a line to a hiring request.', 'The request can be chosen.', prio='medium')
c(F, 'WFP-01', 'Plans are HR only', 'Hamza (line manager)', B, '1. Ask the server for the plans.', 'Refused.', via='server', area='access', prio='high')
# 22 Succession
F = '22 Succession'
c(F, 'WFP-02', 'A critical role and its risk', 'Sana (HR)', B + ' A vacant position.', '1. People > Succession > "Add a critical role".', 'The role shows "Vacant" and "No ready successor".', prio='high', auto=[WT2 + 'shows holders, successors and the reasons for the risk, and withdraws a successor'])
c(F, 'WFP-02', 'Name a successor', 'Sana (HR)', B + ' A critical role.', '1. "Name a successor": Hamza, readiness from a list, review date.', 'The readiness is chosen from a list and the successor stands with it.', prio='high',
  auto=[PL + 'FR_HRM_WFP_02_succession_names_successors_with_the_customers_readiness_and_shows_vacancy_risk_with_its_reasons'])
c(F, 'WFP-02', 'Only HR sees successors', 'Hamza (line manager)', B, '1. Ask the server for the succession page.', 'Refused.', via='server', area='access', prio='critical', auto=[WT2 + 'is denied without either permission and asks nothing'])

# 23 Phone
F = '23 On the phone'
c(F, 'MOB-130, PRF-11', 'Read goals and record progress on the phone', 'Ayesha (employee)', B + ' A goal with a numeric target, actual figure 7.5.', '1. Performance > Goals > update: 60 %, a comment. 2. Open the goal on the web.', 'The phone asks for the same kind of figure as the web; the figure on the web stays.', via='phone', prio='high', auto=[WT + 'FR_HRM_MOB_120_the_app_learning_and_performance_clients_keep_their_contract_with_the_server'])
c(F, 'MOB-131, PRF-11', 'A manager reviews on the phone', 'Hamza (line manager)', B + ' Manager review waiting.', '1. Performance > Reviews > open, rate, send.', 'The review is sent; unsent answers stay as a draft on the phone.', via='phone', prio='high', auto=['controllers.test.ts :: typed answers are kept on the phone, come back over the server copy, and go when the review is sent'])
c(F, 'MOB-130', 'Feedback and improvement plan on the phone', 'Ayesha (employee)', B, '1. Look for feedback and the own plan.', 'Both can be read.', via='phone', prio='low')
c(F, 'MOB-120, LND-10', 'My training on the phone', 'Ayesha (employee)', B + ' A seat, a required item, a certificate.', '1. Learning: seats, required training, certificates.', 'All are listed; the records are kept for reading without a connection.', via='phone', prio='medium',
  auto=[WT + 'FR_HRM_MOB_120_the_app_learning_and_performance_clients_keep_their_contract_with_the_server'])
c(F, 'MOB-120', 'Open the certificate file on the phone', 'Nadia (employee)', B + ' A record with a certificate file.', '1. Learning > the record.', 'The file opens.', via='phone', prio='low')
c(F, 'MOB-120, GHR-02', 'Only own data on the phone', 'Bilal (employee)', B, '1. Read learning and performance on the phone.', 'Only own seats, goals and reviews.', via='phone', area='access', prio='high', auto=[WT + 'FR_HRM_MOB_120_the_app_learning_and_performance_clients_keep_their_contract_with_the_server'])

GAPS = {'FR-HRM-' + k: v for k, v in {
    'PRF-01': 'Differences D3, D15, D16.', 'PRF-02': 'Differences D6, D7, D17, D21, D22.', 'PRF-03': 'Differences D1, D19.', 'PRF-04': 'Differences D1, D2, D4, D5, D18.',
    'PRF-05': 'Differences D9, D21.', 'PRF-06': 'None.', 'PRF-07': 'Difference D14; gaps list B55.', 'PRF-08': 'Difference D14.', 'PRF-09': 'Difference D2; gaps list B41.', 'PRF-11': 'Difference D8.',
    'LND-01': 'Gaps list C74.', 'LND-02': 'Differences D10, D22, D23.', 'LND-03': 'Differences D10, D11.', 'LND-04': 'Difference D12; gaps list C79.', 'LND-05': 'Difference D24.',
    'LND-06': 'Difference D13; gaps list C80.', 'LND-07': 'Not built (gaps list C75).', 'LND-09': 'None.', 'LND-10': 'Gaps list C76.',
    'WFP-01': 'Difference D20; gaps list B14.', 'WFP-02': 'Gaps list B54.',
    'MOB-120': 'Gaps list C76.', 'MOB-130': 'Differences D8; gaps list C77.', 'MOB-131': 'None.'}.items()}
GAPS['GHR-02'] = 'Salary and personal data of the parts of this chapter. Other parts of GHR-02 are covered in their own chapters.'
PARTIAL = {'GHR-02': r'Perform|Review|Learning|Training|Bond|Talent|Planning|Form|Anonym'}

EXPECTED_FAIL = {
    'Open the review form from the list': 'D1', 'The person reads the released result': 'D1',
    'HR and the manager read the answers before sign-off': 'D2',
    'People are told that they must act': 'D3', 'An employee proposes a peer': 'D4', 'The setting is left empty': 'D5', 'Make a company goal': 'D6',
    'Record a figure with proof': 'D7', 'Read goals and record progress on the phone': 'D8', 'The approved rating counts everywhere': 'D9',
    'Nominate a team member who has no training yet': 'D10', 'Add a certificate for somebody with no training yet': 'D10', 'Feedback about the course': 'D11',
    'Compliance report with a renewal': 'D12', 'Enter a bond': 'D13', 'What leaving would cost': 'D13', 'Waive with a second person': 'D13',
    'The receiver is told': 'D14', 'The person is told': 'D14', 'A reminder on the deadline day': 'D15', 'Close a cycle': 'D16', 'The goals stand beside the form': 'D17',
    'Leave a half-written review': 'D18', 'Send a custom or goal-review form': 'D19', 'A line budget on a plan without a budget': 'D20',
    'The approver sees what they approve': 'D21', 'The approver sees old, new and reason': 'D21', 'The name of the certificate': 'D24',
    'Suggestions feed a round of raises': 'gaps list B41', 'Delete a course made by mistake': 'gaps list C74', 'Courses suggested from gaps': 'gaps list C75',
    'Open the certificate file on the phone': 'gaps list C76', 'Feedback and improvement plan on the phone': 'gaps list C77', 'Save a training report as a file': 'gaps list C79',
    'Link a line to a vacancy request': 'gaps list B14', 'Name a successor': 'gaps list B54',
}

HOWTO = [
    ('p', 'An automatic test of a page uses made-up answers, and a test of the server often prepares data directly. Differences D1, D4 and D7 pass every automatic test.'),
    ('h', 'How to carry out a case'),
    ('p', '1. Prepare the test company once, as in "Base data" below. Make a copy of it, so that you can go back.'),
    ('p', '2. Every case starts from the base data, plus what its own preparation says. After a case, put back what it changed.'),
    ('p', '3. Do the steps exactly as written. "People > Reviews" means: menu group People, entry Reviews. A text in quotation marks is written on the screen like that.'),
    ('p', '4. For a case about a review form or result, sign in fresh and do not open "Forms and reviews" first, unless the case says so (difference D1).'),
    ('p', '5. Compare with "Expected result". Fill in the six yellow columns: Result, Version, Date, Tester, Evidence and, when it failed, Fault number.'),
    ('p', '6. "On a count of three" and "at the same moment": two browsers or a test tool; repeat five times. "Server" cases need a technical tester.'),
    ('p', '7. If you find a fault that shows data to the wrong person, do not write it into this file. Tell the coordinator directly.'),
    ('p', '8. A case is written for what the product should do. Some therefore fail in this version; they are listed below.'),
    ('h', 'Base data: people'),
    ('p', 'Company Sample Textiles, Pakistan time, currency PKR. All names are invented. Everybody also holds the shipped role Business User.'),
    ('t', ['Employee number', 'Name', 'Role in the program', 'Line manager', 'Unit'],
     [['E-101', 'Sana (HR)', 'HR Admin and Employee', 'none', 'Human Resources'], ['E-102', 'Omar (HR)', 'HR Admin and Employee', 'none', 'Human Resources'], ['E-103', 'Hamza Khan', 'Line Manager and Employee', 'none', 'Production'],
      ['E-104', 'Ayesha Malik', 'Employee', 'Hamza', 'Production'], ['E-105', 'Bilal Ahmed', 'Employee', 'Hamza', 'Production'], ['E-106', 'Nadia Iqbal', 'Employee', 'Hamza', 'Production'], ['E-107', 'Usman Raza', 'Employee', 'Hamza', 'Production'],
      ['E-108', 'Zara Sheikh', 'Employee', 'none', 'Sales'], ['E-109', 'Rabia Noor', 'Line Manager and Employee', 'none', 'Sales'], ['E-110', 'Kiran Shah', 'Recruiter and Employee', 'Sana', 'Human Resources'],
      ['(not an employee)', 'Tariq and Danish', 'Tenant Admin', '', ''], ['(not an employee)', 'Farah', 'Payroll Manager', '', '']]),
    ('h', 'Base data: the rest'),
    ('p', 'Licence with performance, learning and the phone app. Published appraisal form "Yearly appraisal": scale 1 to 5, a section for employee and manager, competencies "Quality of work" (weight 2) and "Teamwork" (weight 1), a comment. Cycle "Annual 2026". Course "Fire safety" (4 hours, 5000 PKR, certificate Fire warden, 12 months) and "Advanced fire" (needs SAFE). A position OP-1 in Production. All figures are invented and say nothing about the law.'),
    ('h', 'Not covered here'),
    ('p', 'Probation reviews, onboarding surveys and exit forms use the same form designer and are in the recruitment and onboarding chapter. Government confidential reports (FR-HRM-PRF-10), links to learning platforms (FR-HRM-LND-08) and the skills list (FR-HRM-WFP-03) are Release 1.3.'),
]
