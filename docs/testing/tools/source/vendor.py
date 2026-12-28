"""Test cases of the chapter "Vendor console, licences and installation". Make the files with: python3 docs/testing/tools/make_cases.py docs/testing/tools/source/vendor.py"""
NAME, PREFIX = 'vendor', 'VEN'
TITLE = 'Test cases: Vendor console, licences and installation'
CHAPTER = 'Release 1 functionality: Vendor console, licences and installation'
CASES, EXPECTED_FAIL = [], {}


def c(function, reqs, title, role, prep, steps, expected, via='web', area='functional', prio='medium', auto=(), d=None):
    reqs = ', '.join(('FR-' + r) if r[:3] in ('KRN', 'ADM', 'HRM', 'XM-') else r for r in reqs.split())
    steps = '\n'.join(f'{i}. {s.strip()}' for i, s in enumerate(steps.split(' // '), 1))
    CASES.append((function, reqs, title, role, prep, steps, expected, via, area, prio, list(auto)))
    if d:
        EXPECTED_FAIL[title] = d

B, S = 'Base data.', 'server'
OL, OS, PE, LE, SA, RI = 'Platform administrator (Olivia)', 'Platform administrator (Oscar)', 'Provisioning (Peter)', 'Licensing (Lena)', 'Support (Sam)', 'Read only (Rita)'
OP, IS, NO, HA = 'Operator', 'Issuer', 'Tenant administrator (Nora, Harbour Foods)', 'Tenant administrator (Hana, Delta Mills)'
A = dict(area='access', prio='high')

F = '01 Signing in to the vendor console'
c(F, 'ADM-PLT-10', 'Activate and sign in', SA, 'Sam was just added.', 'Open the link in the e-mail. Password Kite-2027! and the code of the app. // Sign out and sign in again.', 'Password and code are asked each time. The first page names the role Support.', prio='critical', auto=['PlatformSignInTests.FR_ADM_PLT_10_an_admin_activates_from_the_link_enrols_an_authenticator_and_signs_in_on_the_console_host_only'])
c(F, 'ADM-PLT-10', 'Five wrong passwords', SA, B, 'Type a wrong password five times. // Type the right one. // Wait 15 minutes and try again.', 'The second step is refused. After 15 minutes it works.', prio='high', auto=['PlatformSignInTests.FR_ADM_PLT_10_five_wrong_passwords_lock_the_platform_account_for_fifteen_minutes'])
c(F, 'ADM-PLT-10', 'A code works once', SA, B, 'Sign in with a code. // Sign out and use the same code again within 30 seconds.', 'The second time is refused.', auto=['PlatformSignInTests.FR_ADM_PLT_10_wrong_authenticator_codes_count_towards_the_lock_and_a_code_is_used_once'], **A)
c(F, 'ADM-PLT-10', 'The session ends', RI, B, 'Sign in and leave the page for 16 minutes. // Click on Customers.', 'The sign-in page appears.', auto=['PlatformSignInTests.FR_ADM_PLT_10_a_session_idle_fifteen_minutes_ends_and_no_session_outlives_eight_hours'], **A)
c(F, 'ADM-PLT-10', 'Customer and vendor do not mix', 'Technical person', 'Tariq is signed in at Sample Textiles, Olivia in the console.', 'Send the sign-in of Tariq to the console. // Send the sign-in of Olivia to Sample Textiles. // Open the console’s pages at the address of Sample Textiles.', 'All three are refused.', via=S, area='access', prio='critical', auto=['PlatformSignInTests.FR_ADM_PLT_10_a_customer_token_is_refused_by_every_platform_endpoint_and_a_platform_token_by_customer_endpoints'])
c(F, 'ADM-PLT-10', 'Many guesses at the same moment', 'Nobody signed in', B, 'Send ten wrong passwords for Sam at the same moment.', 'All are counted. The account is locked.', via=S, area='concurrency', prio='high', auto=['PlatformSignInTests.FR_ADM_PLT_10_review1_parallel_guesses_cannot_pass_the_lock'])

F = '02 The vendor’s people and their roles'
c(F, 'ADM-PLT-10', 'Add a support person', OL, B, 'Platform users > Add platform user: Tina West, tina@vendor.example, Support. // Tina opens the link.', 'Tina is added at once, gets an e-mail and can sign in. The page never shows the link.', prio='high', auto=['PlatformUserTests.FR_ADM_PLT_10_an_admin_adds_a_person_with_one_role_and_the_link_lets_them_in'])
c(F, 'ADM-PLT-10', 'Add a licensing person', 'Platform administrators (Olivia, then Oscar)', B, 'Olivia adds Leo Park, Licensing. // Olivia opens Requests. // Oscar approves.', 'Olivia cannot approve. After Oscar’s approval Leo gets the e-mail.', prio='critical', auto=['PlatformRequestTests.FR_ADM_PLT_10_S117b_adding_a_platform_admin_waits_for_a_second_admin_and_nobody_approves_their_own_request'])
c(F, 'ADM-PLT-10', 'Two people after a new installation', 'Operator, then the first platform administrator', 'A new installation. Olivia is the only person.', 'Olivia adds Oscar as platform administrator. // Follow the guide until Oscar can sign in.', 'Oscar can sign in, using only the pages and the guides.', prio='critical', d='D3')
c(F, 'ADM-PLT-10', 'Wrong input for a person', OL, B, 'Add a person with the e-mail "x". // Add one with the e-mail sam@vendor.example.', 'Both are refused: not an e-mail address, and already used.')
c(F, 'ADM-PLT-10', 'Nobody changes the own account', OL, B, 'Try to disable Olivia. // Try to change her role.', 'Refused. The other administrator must do it.', auto=['PlatformUserTests.FR_ADM_PLT_10_nobody_changes_themselves_and_the_last_admin_who_can_sign_in_is_kept'], **A)
c(F, 'ADM-PLT-10', 'Each role sees only its pages', 'All five roles, one after the other', B, 'Sign in and read the menu. // Open /users, /audit, /customers/new, /fleet, /environments, /support and /push-relay by address.', 'Pages of other roles say "Your platform role may not open this page". Only provisioning opens /customers/new, only the administrator /users.', area='access', prio='critical', auto=['PlatformUserTests.FR_ADM_PLT_10_roles_separate_duties_and_a_refused_request_is_audited'])
c(F, 'ADM-PLT-10', 'A disabled person is out at once', 'Platform administrator (Olivia), support (Tina)', 'Tina is signed in.', 'Olivia disables Tina with a reason. // Tina clicks on any page.', 'Tina is signed out.', auto=['PlatformSignInTests.FR_ADM_PLT_10_a_disabled_platform_user_is_signed_out_at_once'], **A)

F = '03 Requests and the second person'
c(F, 'ADM-PLT-10', 'Nobody decides the own request', PE, 'Peter asked for the maintenance of Harbour Foods.', 'Open Requests.', 'No button Approve at this line, and the text that somebody else must decide.', auto=['PlatformRequestRulesTests.FR_XM_32_S117b_nobody_decides_their_own_request_nor_that_of_a_person_they_made_and_a_request_ends_after_seven_days'], area='access', prio='critical')
c(F, 'ADM-PLT-10', 'Not by a person whom the asker created', 'Platform administrators', 'Olivia created Oscar. Olivia asked for a new licensing person.', 'Oscar presses Approve.', 'Refused with the reason that Olivia made his account.', auto=['PlatformRequestTests.FR_ADM_PLT_10_S117b_a_person_the_asker_created_cannot_approve_the_askers_requests'], **A)
c(F, 'ADM-PLT-03', 'Licensing decides only about licences', LE, 'An open request to move a customer.', 'Try to approve it.', 'Refused. Only a platform administrator may decide.', auto=['PlatformRequestTests.FR_ADM_PLT_10_S117b_only_platform_admins_decide_and_a_request_ends_after_seven_days_or_when_withdrawn'], **A)
c(F, 'ADM-PLT-10', 'A request ends', PE, 'A request that is 8 days old.', 'Oscar tries to approve it. // Peter asks again.', 'The old one is over. The new one can be approved.', prio='low', auto=['PlatformRequestTests.FR_ADM_PLT_10_S117b_only_platform_admins_decide_and_a_request_ends_after_seven_days_or_when_withdrawn'])
c(F, 'ADM-PLT-11', 'Two approvals at the same moment', 'Platform administrators (Olivia and Oscar)', 'An open request of Peter.', 'Both press Approve at the same moment.', 'One approval counts. The other person reads that the request is already decided. The action runs once.', area='concurrency', prio='high')

F = '04 The vendor’s audit'
c(F, 'ADM-PLT-10', 'Find an action', RI, 'Peter created Harbour Foods today.', 'Platform audit: customer harbour, today. Search.', 'Every step with the time, Peter’s e-mail and the address of his computer.', auto=['PlatformUserTests.FR_ADM_PLT_10_the_audit_screen_finds_actions_by_person_action_and_outcome'])
c(F, 'ADM-PLT-10', 'Refused attempts are kept', RI, 'Sam tried to create a customer.', 'Platform audit: outcome Refused.', 'The attempt stands there with Sam’s name.', auto=['PlatformUserTests.FR_ADM_PLT_10_roles_separate_duties_and_a_refused_request_is_audited'])
c(F, 'ADM-PLT-10', 'No right to read', PE, B, 'Open /audit by address.', '"Your platform role may not open this page."', auto=['PlatformRolesTests.FR_ADM_PLT_10_provisioning_licensing_and_support_never_share_a_duty'], **A)

F = '05 The list of customers'
c(F, 'ADM-PLT-01 KRN-TEN-01', 'Find and sort', RI, 'Sample Textiles and Harbour Foods exist.', 'Search "har". // Clear. Sort by storage, largest first. // Save the filter "Active" as a view.', 'One customer, then both in the right order. The view stands in the list of this person only.', auto=['PlatformCustomerTests.FR_ADM_PLT_01_the_list_shows_every_customer_with_its_columns_and_filters_sorts_and_pages'])
c(F, 'ADM-PLT-01', 'Health', RI, 'Harbour Foods has a backup of today, Sample Textiles has none.', 'Read the column Health.', 'Harbour Foods "Healthy", Sample Textiles "Needs attention".', auto=['PlatformCustomerTests.FR_ADM_PLT_01_the_licence_state_follows_the_end_date_and_health_follows_the_backup'])
c(F, 'ADM-PLT-01', 'The file', RI, B, 'Press "Export CSV".', 'Two lines, the name of the person and the time at the top. The export stands in the audit.', auto=['PlatformCustomerTests.FR_ADM_PLT_01_saved_views_belong_to_the_person_and_the_export_is_csv_with_formulas_made_safe_and_in_the_audit'])
c(F, 'ADM-PLT-01', 'No business data', RI, 'Sample Textiles has 16 employees.', 'Open the customer. Read all three tabs.', 'Numbers, dates and codes only. No name of an employee, no amount.', auto=['PlatformCustomerTests.FR_ADM_PLT_01_the_detail_page_shows_domains_entitlement_and_usage_and_never_business_data'], **A)
c(F, 'ADM-PLT-01', 'A customer with its own server is in the list', RI, 'The licence of Delta Mills was recorded.', 'Search "delta" under Customers.', 'Delta Mills, marked as a customer with its own server.', prio='low', d='D17')
c(F, 'ADM-PLT-01', 'Words a person understands', RI, B, 'Read the first page of the console, the column Version and the licence page of a customer.', 'No text about things that "arrive later". Versions such as 1.9.0. No codes such as "saas" or "hrm".', prio='low', d='D15')

F = '06 Creating a customer'
c(F, 'ADM-PLT-02 KRN-TEN-02', 'Create Harbour Foods', PE, 'A signed licence for the code harbour.', 'New customer: harbour, Harbour Foods, PK, PKR, Micro. // Server main. // Address harbour.erp.example. // Nora Head, nora.head@harbour.example. // Paste the licence and create.', 'Nine steps end with "done". Every check at the end is green. Nora gets an e-mail and can sign in.', prio='critical', auto=['PlatformOperationsTests.FR_ADM_PLT_02_a_provisioning_person_creates_a_customer_sees_its_steps_and_the_smoke_test_passes'])
c(F, 'ADM-PLT-02', 'Wrong code, currency and address', PE, B, 'Code "Harbour!". // Currency PKRR. // Address 10.0.0.1. // Address of Sample Textiles.', 'Each is refused before anything is made.', auto=['customers-model.test.ts :: names what is wrong with the details'])
c(F, 'KRN-TEN-02 KRN-ENT-01', 'A licence that was changed', PE, 'In the signed licence 6 users were changed to 600.', 'Create the customer with it.', 'It stops at the first step: the signature is not valid. No database is made.', area='access', prio='critical', auto=['ProvisioningAndMigrationTests.FR_KRN_TEN_02_an_entitlement_with_a_bad_signature_or_for_another_customer_stops_provisioning_before_anything_is_created'])
c(F, 'ADM-PLT-02', 'Go on after a failure', PE, 'A step failed because the server had no room. Room was made.', 'Press Retry.', 'The steps that were done are not repeated. The customer is active, everything exists once.', prio='high', auto=['PlatformOperationsTests.FR_ADM_PLT_02_a_failed_step_shows_which_step_and_the_same_call_retries_it'])
c(F, 'ADM-PLT-02', 'Correct a wrong licence after a failure', PE, 'Creating stopped because the pasted licence was wrong.', 'Correct the licence on this page and go on. // Or: leave the page, open the customer and go on there.', 'Both ways work without typing the rest again.', prio='high', d='D12')
c(F, 'ADM-PLT-02', 'Send the invitation again', PE, 'Nora lost the e-mail. The link is 73 hours old.', 'Open the customer in the console and send the invitation again.', 'Nora gets a new e-mail. The old link does not work.', prio='high', d='D13')
c(F, 'ADM-PLT-02', 'Choose the pack', PE, 'The licence holds the Pakistan pack.', 'Choose the Pakistan pack while creating the customer.', 'The pack is installed when the customer is ready.', prio='low', d='D19')
c(F, 'KRN-TEN-02', 'Two people create the same customer', 'Two provisioning people', B, 'Both start with the code harbour at the same moment.', 'One run works, the other one waits and then sees that it is done. One database exists.', via=S, area='concurrency', prio='high', auto=['ProvisioningRaceTests.FR_KRN_TEN_02_R031_a_second_run_for_the_same_customer_waits_and_then_stops_because_the_first_run_finished'])
c(F, 'ADM-PLT-02', 'Support cannot create customers', SA, B, 'Open /customers/new by address.', 'Refused.', auto=['PlatformOperationsTests.FR_ADM_PLT_11_only_provisioning_creates_customers_and_legal_hold_is_a_platform_admins_with_a_reason'], **A)

F = '07 Keeping customers apart'
c(F, 'KRN-TEN-03 NFR-09', 'One customer’s data at the other', 'Technical person', 'Tariq is signed in at Sample Textiles, Nora at Harbour Foods.', 'Send Nora’s sign-in to Sample Textiles. // Send Tariq’s sign-in to Harbour Foods. // As Nora ask for the number of a company of Sample Textiles.', 'Refused, refused, not found.', via=S, area='access', prio='critical', auto=['TenantIsolationAndResolutionTests.FR_KRN_TEN_03_data_written_through_the_api_for_one_customer_is_never_visible_to_the_other'])
c(F, 'KRN-TEN-04', 'Another customer named in the request', 'Technical person', 'Nora is signed in.', 'Ask for the companies with tenant=sample in the address and in the head of the request.', 'Only Harbour Foods.', via=S, area='access', prio='critical', auto=['TenantIsolationAndResolutionTests.FR_KRN_TEN_04_the_customer_is_never_taken_from_query_string_body_or_headers'])
c(F, 'KRN-TEN-04', 'An unknown address', 'Nobody signed in', B, 'Open nobody.erp.example.', '"Not found". Nothing else is told.', auto=['TenantIsolationAndResolutionTests.FR_KRN_TEN_04_an_unknown_or_forged_host_is_refused_with_404'], **A)
c(F, 'KRN-TEN-03', 'The database user of one customer', 'Technical person', B, 'Sign in to the database of Sample Textiles with the user of Harbour Foods.', 'Refused by the database.', via=S, area='access', prio='critical', auto=['TenantIsolationAndResolutionTests.CR004_a_customer_login_cannot_connect_to_another_customers_database'])
c(F, 'NFR-22', 'No special program for one customer', 'Technical person', 'Two customers with different licences, colours and settings.', 'Compare the installed program of both.', 'The same program. Only data and settings differ.', via=S, prio='low')
c(F, 'NFR-09', 'A neighbour with a large payroll', 'Technical person', 'Customer A with 50,000 employees and customer B with 200 on one server.', 'Calculate the payroll of A. // Measure the employee list of B before and during it.', 'B is at most one and a half times slower.', via=S, d='D24')

F = '08 What a licence is'
c(F, 'KRN-ENT-10 KRN-ENT-02', 'Sign without a network', IS, 'A computer without a network, with the key and the program.', 'Sign the draft for Delta Mills. // Sign it again.', 'Both files are valid. Each has its own number.', via=S, prio='high', auto=['LicenceTrustTests.FR_KRN_ENT_10_every_signed_file_has_a_unique_licence_id_kept_with_the_entitlement_and_the_file_rebuilt_from_it_still_verifies'])
c(F, 'KRN-ENT-01', 'One changed letter', IS, 'A signed licence.', 'Change one number in it and hand it in.', 'Refused: the file was changed after signing.', via=S, area='access', prio='critical', auto=['TenancyUnitTests.FR_KRN_ENT_01_any_change_to_a_signed_entitlement_breaks_the_signature'])
c(F, 'ADM-PLT-04', 'The list of licences', LE, 'Five versions for Harbour Foods, one taken back.', 'Licences, packs and capacity > Licences. Search harbour.', 'All five with their state. The one that was taken back names the reason. No key is shown.', auto=['PlatformCustomerTests.FR_ADM_PLT_04_the_console_lists_issued_licences_with_revocation_and_never_a_key_or_signature'])
c(F, 'ADM-PLT-04', 'Record a licence for a customer’s own server', LE, 'The signed licence of Delta Mills.', 'Record it in the console.', 'It stands in the list as "own server". Support may not record it.', prio='low', d='D18')
c(F, 'KRN-ENT-01', 'The editions are decided', 'Product owner', 'The three templates.', 'Compare functions and limits with the price list.', 'They are the same.', via=S, d='D22')

F = '09 Changing a licence'
c(F, 'ADM-PLT-03', 'Ask for more users', LE, 'Harbour Foods has 6 named users.', 'Entitlements > Change the entitlement: from 01.01.2027, users.named=8, reason. // Show the difference. // Ask for approval.', 'The difference shows 6 and 8. The request stands under Requests.', prio='critical', auto=['PlatformEntitlementTests.FR_ADM_PLT_03_a_licensing_person_adds_a_module_from_next_month_a_second_person_approves_and_the_history_names_both'], d='D1')
c(F, 'ADM-PLT-03 KRN-ENT-10', 'Apply the signed file', LE, 'An approved request. The issuer signed the text with the program’s own command.', 'Requests > Apply the signed file.', 'The new version is in force. The history names who asked, approved and applied.', prio='critical', auto=['PlatformEntitlementTests.FR_ADM_PLT_03_a_licensing_person_adds_a_module_from_next_month_a_second_person_approves_and_the_history_names_both'], d='D2')
c(F, 'ADM-PLT-03', 'Another file than the approved one', LE, 'An approved request for 8 users. A signed file for 80 users.', 'Apply this file.', 'Refused: not the approved text. The request stays open.', auto=['PlatformEntitlementTests.FR_ADM_PLT_03_a_licensing_person_adds_a_module_from_next_month_a_second_person_approves_and_the_history_names_both'], **A)
c(F, 'ADM-PLT-03', 'Add the function recruitment', LE, 'Harbour Foods has no recruitment.', 'Change the entitlement and add the function recruitment.', 'The form offers all functions and shows which are in force.', prio='high', d='D6')
c(F, 'ADM-PLT-03', 'Wrong input for a licence change', LE, B, 'Limit users.nope=8. // Limit users.named=-1. // Module finance. // End before the start.', 'Each is refused with a text that names the mistake.', auto=['EntitlementTests.FR_ADM_PLT_03_Spec02_25_apply_refuses_tampered_wrong_customer_old_version_unknown_or_revoked_key_broken_claims_and_expired_with_the_reason'])
c(F, 'ADM-PLT-03', 'By command with the right role', 'Operator with licensing (Lena), then with support (Sam)', 'A signed file, version 2.', 'Give the command with Sam’s code. // Give it with Lena’s code. // Give it again.', 'Refused, then in force, then refused because the version is not higher.', via=S, area='access', prio='high', auto=['PlatformCommandLineTests.FR_ADM_PLT_10_R037_entitlement_apply_without_as_and_a_valid_code_is_refused_and_with_them_it_is_audited'])

F = '10 The states of a licence'
c(F, 'KRN-ENT-04', 'Ending soon', NO, 'The licence ends on 10 January 2027. Today is 28 December 2026.', 'Open any page.', 'A strip says that the licence ends on 10 January 2027. Everything works.', prio='high', d='D16')
c(F, 'KRN-ENT-04', 'Day by day after the end', NO, 'Periods 14 and 30 days.', 'Look on the day after the end, on day 15 and on day 45.', 'Everything works with a strip; then only reading and exports; then only the licence page and exports.', via=S, prio='critical', auto=['EntitlementTests.FR_KRN_ENT_04_KRN_TEN_09_each_state_is_reached_on_its_day_recorded_once_announced_and_a_scheduled_entitlement_restores_full_use'])
c(F, 'KRN-ENT-04', 'Read only', NO, 'State "read only".', 'Open the companies. // Save a change. // Save a list as a file.', 'Reading works, saving is refused with the reason, the file is made.', area='access', prio='high', auto=['TenantIsolationAndResolutionTests.FR_KRN_TEN_09_FR_KRN_ENT_04_read_only_serves_reads_and_refuses_changes_and_locked_serves_only_the_licence_page_and_exports'])
c(F, 'KRN-ENT-04', 'Open again with a new licence', LE, 'Harbour Foods is locked.', 'Apply a licence until 31 December 2027.', 'Everything works after half a minute. No data is missing.', via=S, prio='high', auto=['EntitlementTests.FR_KRN_ENT_04_KRN_TEN_09_each_state_is_reached_on_its_day_recorded_once_announced_and_a_scheduled_entitlement_restores_full_use'])

F = '11 Limits and licensed functions'
c(F, 'KRN-ENT-05', 'One person too many', NO, 'Three named users allowed, three are active.', 'Invite a fourth person. // The person opens the link.', 'Refused with the name of the limit and "3 of 3". Nora gets a notice.', prio='high', auto=['EntitlementTests.FR_KRN_ENT_05_FR_ADM_USR_08_named_users_warn_once_at_the_threshold_then_stop_with_a_message_naming_the_limit_and_the_loop_copies_each_event_once'])
c(F, 'KRN-ENT-05', 'Too many at the same time', NO, 'Three people at the same time allowed, three are signed in.', 'A fourth person signs in. // One signs out. The fourth tries again.', 'Refused, then it works.', auto=['EntitlementTests.FR_ADM_USR_08_concurrent_users_are_counted_at_sign_in_a_signed_in_user_may_sign_in_again_and_a_lowered_limit_blocks_only_new_seats'])
c(F, 'KRN-ENT-05', 'The last place, twice', NO, 'One place is free.', 'Two administrators activate a person at the same moment.', 'One works, the other one is refused.', via=S, area='concurrency', prio='high', auto=['EntitlementTests.FR_KRN_IAM_18_two_administrators_taking_the_last_seat_at_the_same_time_cannot_both_succeed'])
c(F, 'KRN-ENT-05', 'One company, one allowed', NO, 'A licence for one company. One company exists.', 'Open any page. // Add a second company.', 'No warning at the first step. The second company is refused with the name of the limit.', prio='low', d='D16')
c(F, 'KRN-ENT-03', 'Without payroll', NO, 'The licence without payroll is in force.', 'Read the menu. // Open /payroll/runs by address. // Take payroll into the licence again.', 'No payroll in the menu, the page is not found. Afterwards everything is there as before.', area='access', prio='high', auto=['EntitlementTests.FR_KRN_ENT_03_FR_KRN_TEN_02_adding_a_module_installs_its_schema_removing_it_keeps_the_data_and_an_unlicensed_endpoint_answers_like_a_missing_one'])

F = '12 Use and the monthly statement'
c(F, 'KRN-ENT-06 ADM-OPS-07', 'The statement of a month', NO, 'December 2026.', 'Licence > Monthly usage statements: 2026-12. Show.', 'Named users, employees and companies with limit and percentage. The highest day counts.', auto=['EntitlementTests.FR_KRN_ENT_06_FR_ADM_OPS_07_monthly_values_keep_the_highest_daily_reading_and_the_statement_matches_the_counted_data'])
c(F, 'KRN-ENT-06 ADM-OPS-07', 'Storage in the right unit', HA, 'The database has 75 MB, the limit is 50 GB.', 'Read "File storage in GB" in the statement and under the limits.', '0.07 in both places.', prio='high', d='D8')
c(F, 'ADM-OPS-07', 'Who may read the licence', 'Business user of Harbour Foods', B, 'Look for Licence in the menu. // Open /settings/licence by address.', 'Not in the menu, and refused.', auto=['EntitlementTests.FR_ADM_OPS_07_ruling_Q16_tenant_admin_and_auditor_read_the_licence_company_admin_and_business_user_do_not_and_capabilities_serve_every_user'], **A)

F = '13 Protection of the licence'
c(F, 'KRN-ENT-07', 'Change the licence in the database', 'Technical person', 'A test system.', 'Change 8 users to 900 in the database. // Open the customer. // Put the old value back.', 'Within half a minute the customer is locked. Afterwards it works again.', via=S, area='access', prio='critical', auto=['LicenceTrustTests.FR_KRN_ENT_07_review_M1_a_licence_row_changed_after_signing_gives_no_licence_to_web_requests_until_the_vendor_file_is_applied_again'])
c(F, 'KRN-ENT-07', 'Turn the clock back', OP, 'A licence that ended yesterday.', 'Set the server’s clock back by three days.', 'The state does not change. A critical entry and an alert appear.', via=S, area='access', prio='high', auto=['LicenceTrustTests.FR_KRN_ENT_07_a_clock_turned_back_is_recorded_once_a_day_with_an_alert_and_the_licence_is_worked_out_at_the_highest_time_seen'])
c(F, 'KRN-ENT-07', 'The clock was ahead by mistake', 'Licensing (Lena), then platform administrator (Olivia)', 'The clock was one year ahead for an hour. The licence counts as ended.', 'Lena asks for the reset with a reason. // Olivia approves. // Lena applies it within 24 hours.', 'The licence is active again. The reset is a critical entry with three names.', via=S, auto=['LicenceTrustTests.FR_KRN_ENT_07_review_M5_a_clock_set_ahead_by_mistake_is_put_right_by_an_approved_reset_and_a_later_rollback_is_still_found'])
c(F, 'KRN-ENT-10', 'Take a licence back', 'Licensing (Lena), then support (Sam)', 'Harbour Foods uses version 4.', 'Sam gives the command. // Lena gives it with a reason. // Nora saves a change. // Lena applies version 5.', 'Sam is refused. Then Harbour Foods can only read. With version 5 everything works.', via=S, area='access', prio='high', auto=['LicenceTrustTests.FR_KRN_ENT_10_a_revoked_licence_is_refused_at_apply_and_a_verified_list_makes_the_licence_in_force_read_only_never_locked_until_a_new_file'])

F = '14 Suspending, resuming and legal hold'
c(F, 'ADM-PLT-11 KRN-TEN-09', 'Suspend a customer', 'Provisioning (Peter), then platform administrator (Olivia)', 'Harbour Foods is active.', 'Peter: Suspend, reason "Not paid since October". // Olivia approves. // Nora opens Users, Licence and Exports.', 'Users is closed, Licence and Exports work. Nothing is deleted.', prio='critical', auto=['PlatformEntitlementTests.FR_ADM_PLT_11_suspend_and_resume_are_asked_by_provisioning_and_approved_by_a_platform_admin'], d='D1')
c(F, 'KRN-TEN-09 KRN-ENT-04', 'The customer is told', NO, 'Harbour Foods is suspended.', 'Sign in and open Users.', 'A clear text: this customer is suspended, please ask the provider.', d='D14')
c(F, 'ADM-PLT-11', 'Who may not suspend', LE, B, 'Look for the button Suspend. // Try to approve a request for suspending.', 'No button, and refused.', auto=['PlatformRequestRulesTests.FR_ADM_PLT_03_each_kind_is_approved_only_by_its_roles'], **A)
c(F, 'ADM-PLT-11', 'Legal hold', OL, B, 'Put on legal hold without a reason. // With the reason "Court order 12". // Take it off.', 'Refused, on, off. All stand in the audit.', auto=['PlatformOperationsTests.FR_ADM_PLT_11_only_provisioning_creates_customers_and_legal_hold_is_a_platform_admins_with_a_reason'])
c(F, 'ADM-PLT-11 KRN-TEN-01', 'A customer leaves', 'Provisioning and platform administrator', 'The contract of Harbour Foods has ended. All data was handed over.', 'Mark the customer as leaving. // After the waiting time delete it, with a second person. // Try the same with a customer on legal hold.', 'Deleted, and the audit keeps the proof. The customer on legal hold is refused.', prio='high', d='D9')

F = '15 The customer’s own address and look'
c(F, 'KRN-TEN-08', 'An own address', 'Operator with provisioning', 'hr.harbourfoods.example points to the server.', 'Register the address. Open it. // Give the command for the check. Open it again.', 'First "not found", after the check the sign-in page of Harbour Foods.', via=S, auto=['TenantDomainTests.FR_KRN_TEN_08_a_custom_domain_is_served_only_after_its_check_and_never_again_once_removed'])
c(F, 'KRN-TEN-08', 'An address of somebody else', 'Operator with provisioning', 'The address belongs to Harbour Foods.', 'Register it for Sample Textiles.', 'Refused: already registered.', via=S, auto=['TenantDomainTests.FR_KRN_TEN_08_a_custom_domain_is_served_only_after_its_check_and_never_again_once_removed'], **A)
c(F, 'KRN-TEN-08', 'A colour nobody can read', NO, B, 'Accent colour #ffff00 with text #ffffff.', 'Refused, because the contrast is too small.', prio='low', auto=['S174a2UnitTests.FR_KRN_TEN_08_accent_colours_must_reach_AA_contrast_and_the_rule_uses_the_light_theme_background_token'])

F = '16 Moving a customer to another server'
c(F, 'KRN-TEN-06 ADM-PLT-11', 'Move Harbour Foods', 'Provisioning (Peter), then platform administrator (Oscar)', 'Servers main and second.', 'Peter gives the command to move without a request. // He asks with a reason. Oscar approves. // Peter gives the command.', 'First refused. Then every table is compared and the customer works on "second", region pk-2. The old database is still there.', via=S, prio='critical', auto=['TenantMoveTests.FR_KRN_TEN_06_an_approved_move_restores_verifies_and_switches_cluster_and_region_and_the_customer_keeps_every_row'])
c(F, 'KRN-TEN-06', 'One table differs', 'Operator', 'A test in which the copy misses one line.', 'Move the customer.', 'Nothing is switched. The customer works on the old server.', via=S, prio='high', auto=['TenantMoveTests.FR_KRN_TEN_06_review_M6_a_copy_that_differs_switches_nothing_drops_the_copy_and_the_source_serves_again'])
c(F, 'KRN-TEN-06', 'The move is interrupted', 'Operator', 'The command was stopped in the middle.', 'Give the command to undo the move.', 'The customer works on the old server. The approval can be used again.', via=S, auto=['TenantMoveTests.FR_KRN_TEN_06_review_M3_a_move_stopped_half_way_is_recovered_by_move_abort_and_the_request_stays_usable'])
c(F, 'KRN-TEN-06', 'No right to move', 'Operator with support (Sam)', B, 'Give the command to ask for a move with Sam’s code.', 'Refused because of the role. The attempt stands in the audit.', via=S, **A)
c(F, 'ADM-PLT-11', 'Move from a page', PE, 'Capacity names Harbour Foods as a customer who could move.', 'Start the move there.', 'The request is made and the move runs after the approval.', prio='low', d='D18')

F = '17 Test copies'
c(F, 'KRN-TEN-05 KRN-INT-08', 'Make a UAT copy', PE, 'Harbour Foods has 9 people with ordinary names that are not in any list.', 'Environments > New copy: harbour, UAT, administrator nora.head@harbour.example. // Read the people in the copy. // Sign in with the old password.', 'Eight steps, all done. Every name and e-mail is invented. The old password does not work.', prio='high', auto=['EnvironmentTests.FR_KRN_TEN_05_S163b_a_uat_copy_is_a_separate_masked_database_with_its_own_host_logins_and_keys_and_holds_no_seeded_value'])
c(F, 'KRN-TEN-05', 'A second copy after the first was removed', PE, 'The UAT copy of Harbour Foods was removed.', 'Make a new UAT copy.', 'It is made like the first one.', prio='critical', d='D4')
c(F, 'KRN-TEN-05', 'An employee with the name of a bank', PE, 'The Pakistan pack is installed. One person is named Imran Habib.', 'Make a UAT copy.', 'It is made. The name is replaced. "Habib Bank" stays in the list of banks.', prio='critical', d='D5')
c(F, 'KRN-TEN-05', 'E-mails of a copy', 'Tenant administrator of the copy', 'The list of recipients holds only tester@harbour.example.', 'Let the copy send an e-mail to this person and to another one.', 'Only the first one arrives. The other one is marked as not sent.', via=S, area='access', prio='critical', auto=['OutboundTests.FR_KRN_TEN_05_S163b_a_copy_sends_e_mail_only_to_its_allow_list_and_production_sends_to_everyone'])
c(F, 'KRN-TEN-05', 'A field without a rule for masking', 'Technical person', 'A test field for personal data without a rule.', 'Make a copy.', 'No copy is made. The field is named in the audit.', via=S, area='access', prio='high', auto=['EnvironmentTests.FR_KRN_TEN_05_S163b_masking_fails_closed_when_a_classed_column_has_no_rule'])
c(F, 'KRN-TEN-05', 'Wrong input for a test copy', PE, 'A UAT copy exists.', 'Ask for a second UAT copy. // Ask for a sandbox for 200 days.', 'Both are refused with the reason.', prio='low')
c(F, 'KRN-TEN-05', 'No right to make or remove', SA, 'A UAT copy exists.', 'Look for "New copy" and "Retire".', 'The list can be read, the buttons are missing.', auto=['EnvironmentUnitTests.FR_ADM_PLT_10_only_provisioning_makes_copies_and_only_support_asks_for_access'], **A)
c(F, 'KRN-INT-08', 'A sandbox for a partner', 'Tenant administrator of the sandbox', 'A sandbox for 14 days.', 'Read the strip at the top. // Wait 15 days.', 'The strip says "Sandbox" and the date. Then the sandbox is gone.', auto=['EnvironmentTests.FR_KRN_INT_08_a_partner_sandbox_says_where_to_connect_and_production_and_uat_never_do'])

F = '18 Making and publishing packs'
c(F, 'KRN-CFG-07', 'Check a pack', 'Pack author', 'The Pakistan pack 1.1.0.', 'Give the command to check it. // Break one table and check again.', '"valid, 114 objects". Then the broken table is named. Nothing is changed.', via=S, auto=['PackAuthoringTests.FR_KRN_CFG_07_every_pack_source_in_the_repository_validates_and_the_folder_is_left_untouched', 'PackAuthoringTests.FR_KRN_CFG_07_a_broken_pack_is_reported_not_thrown_and_a_missing_urdu_note_is_a_warning'])
c(F, 'KRN-CFG-07', 'Every part names an expert', 'Pack author', 'The Pakistan pack 1.1.0.', 'Check the pack.', 'No warning about missing experts.', via=S, prio='high', d='D23')
c(F, 'ADM-PLT-06', 'Who runs which version', LE, 'Both customers use 1.1.0.', 'Licences, packs and capacity > Packs.', '"2: harbour, sample" behind version 1.1.0.', auto=['estate.test.tsx :: FR-ADM-PLT-06 shows which customers run which pack version'])
c(F, 'ADM-PLT-06', 'Publish without the right or the signature', 'Operator with support, then with provisioning', 'A pack without a signature.', 'Publish it with Sam’s code. // Publish it with Peter’s code.', 'Refused because of the role, then because of the signature.', via=S, **A)

F = '19 Room and health of the servers'
c(F, 'ADM-PLT-08', 'Measure', LE, 'Two customers on two servers.', 'Capacity > Measure now.', 'Both servers with the number of customers and the size. The largest customer stands first.', auto=['PlatformCustomerTests.FR_ADM_PLT_08_the_report_measures_a_customer_and_the_console_shows_capacity_slow_tenants_alerts_and_move_candidates'])
c(F, 'ADM-PLT-08', 'A job that waits', RI, 'The worker was stopped for 30 minutes.', 'Capacity > Measure now.', '"Needs attention" names the customer and the waiting job.', auto=['PlatformCustomerTests.FR_ADM_PLT_08_the_report_measures_a_customer_and_the_console_shows_capacity_slow_tenants_alerts_and_move_candidates'])
c(F, 'ADM-PLT-08', 'Customers do not see it', 'Technical person', 'Tariq is signed in at Sample Textiles.', 'Ask the console for the capacity with Tariq’s sign-in.', 'Refused.', via=S, auto=['PlatformSignInTests.FR_ADM_PLT_10_a_customer_token_is_refused_by_every_platform_endpoint_and_a_platform_token_by_customer_endpoints'], **A)
c(F, 'NFR-18', 'Speed and errors of one customer', OP, 'Harbour Foods complains that pages are slow.', 'Look for the answer times and errors of this customer today.', 'Figures for each hour.', prio='low', d='D20')

F = '20 Releases for many customers'
c(F, 'KRN-TEN-11 ADM-PLT-05', 'A release with a first customer', 'Provisioning (Peter), then platform administrator (Olivia)', 'A new version is on the server. Both customers wait for it.', 'Fleet > Plan a release: first harbour, limit 10, two at once, backup. // Start with a reason. // Olivia approves.', 'Harbour runs alone, then Sample. Both "done", each with a backup.', prio='critical', auto=['FleetConsoleTests.FR_ADM_PLT_05_a_release_over_production_is_asked_approved_by_another_person_run_by_the_host_and_logs_no_customer_value'])
c(F, 'KRN-TEN-11', 'The first customer fails', PE, 'The update of harbour fails (test).', 'Watch the run. // Open Sample Textiles. // Repair the cause, retry, resume.', 'The run stops. Harbour is closed for maintenance, Sample works on the old version. Then both are done.', via=S, prio='critical', auto=['FleetRunTests.FR_KRN_TEN_11_a_failed_canary_stops_the_run_before_any_other_tenant_and_resume_waits_until_it_is_retried'])
c(F, 'ADM-PLT-05', 'Go back to the backup', 'Provisioning, then platform administrator', 'The update of one customer failed.', 'Ask to go back with a reason. // The second person reads what is lost and approves.', 'The customer has the data of the backup. What was typed afterwards is named as lost.', via=S, prio='high', auto=['FleetRunTests.FR_ADM_PLT_05_a_rollback_restores_the_pre_migration_backup_after_a_second_person_approves_and_keeps_the_tenant_in_maintenance'])
c(F, 'KRN-TEN-11', 'Wrong input and a second plan', PE, 'One release is planned.', 'Plan without a failure limit. // With 40 customers at once. // Plan a second release.', 'All three are refused with the reason.', auto=['FleetRulesTests.FR_KRN_TEN_11_the_failure_limit_and_the_parallelism_have_no_default'])
c(F, 'ADM-PLT-05', 'Support only looks', SA, B, 'Open Fleet.', 'The page opens. "Plan a release" is missing.', auto=['FleetRulesTests.FR_ADM_PLT_05_fleet_permissions_follow_the_role_matrix_and_fleet_requests_are_approved_by_another_admin'], **A)
c(F, 'KRN-TEN-11', 'Close one customer by hand', 'Provisioning (Peter), then platform administrator (Oscar)', 'Both customers work.', 'Peter asks to put harbour into maintenance. Oscar approves. // Open both customers. // Take it out again.', 'Harbour says that the system is being maintained, Sample works. Then both work.', auto=['FleetRunTests.FR_KRN_TEN_11_maintenance_by_hand_waits_for_a_second_person_and_switches_the_customer_off_and_on'])
c(F, 'KRN-TEN-11', 'The server restarts during a release', OP, 'A release over ten customers is running.', 'Restart the console. // Press Resume. // A second person presses Resume at the same moment.', 'The rest is done once. No step runs twice.', via=S, area='concurrency', prio='high', auto=['FleetRunTests.FR_KRN_TEN_11_an_interrupted_run_resumes_from_its_checkpoints_without_applying_a_migration_twice_and_abort_skips_the_rest'])

F = '21 Support access, seen by the vendor'
c(F, 'KRN-TEN-12 ADM-PLT-09', 'Ask, open and end', 'Support (Sam), then tenant administrator (Tariq)', B, 'Sam asks for "configuration", 60 minutes, reason "Ticket 4711". Tries to open. // Tariq approves. Sam opens. // Tariq ends it. Sam clicks on.', 'First refused, then read only, then closed. Every page stands in both audits.', prio='critical', auto=['SupportGrantTests.FR_KRN_TEN_12_S163b_a_grant_is_asked_approved_by_the_customer_read_only_audited_on_both_sides_and_ends_at_a_revoke'])
c(F, 'KRN-TEN-12', 'Another customer', SA, 'An approved access to Sample Textiles.', 'Use it at Harbour Foods.', 'Refused.', via=S, area='access', prio='critical', auto=['SupportGrantTests.FR_KRN_TEN_12_S163b_a_grant_for_one_customer_is_refused_on_another_and_ends_at_its_end'])
c(F, 'ADM-PLT-09', 'Others cannot ask', PE, B, 'Open /support by address.', 'Refused.', auto=['PlatformRolesTests.FR_ADM_PLT_10_provisioning_licensing_and_support_never_share_a_duty'], **A)

F = '22 Notices to phones through the vendor'
c(F, 'KRN-NTF-09', 'Let an installation register', LE, 'Delta Mills has the phone app in its licence.', 'Push relay > Open a registration window: delta, 24 hours, reason. // Open a second one for delta. // The operator at Delta registers.', 'The window is open. The second is refused. After registering the window is used.', auto=['push-relay.test.tsx :: opens a window for a typed licence code, checking 1 to 72 hours first'])
c(F, 'KRN-NTF-09', 'Wrong hours', LE, B, 'Open a window for 100 hours.', 'Refused: 1 to 72.', prio='low', auto=['push-relay-model.test.ts :: refuses hours outside 1 to 72 or not whole'])
c(F, 'KRN-NTF-09', 'Block and open again', 'Licensing (Lena), then platform administrator (Olivia)', 'Delta is registered.', 'Lena blocks delta with a reason. // She asks to open it again. // Olivia approves.', 'Blocking works at once. Opening waits for Olivia.', area='access', auto=['push-relay.test.tsx :: asks for the unblock of a blocked licence'])

F = '23 Installing the program'
c(F, 'NFR-20 KRN-TEN-07', 'Install for the vendor and for a customer', OP, 'Two empty servers with PostgreSQL 16. The same version.', 'Install with the form "saas" on the first and "onprem" on the second. // Start the short check on both.', 'Both end with "done". 15 checks are good on each.', via=S, prio='critical')
c(F, 'NFR-20', 'A file was changed', OP, 'One file of the unpacked package was changed.', 'Start the installer.', 'It stops and names the file.', via=S, area='access', prio='critical', auto=['ReleaseManifestTests.S153b_a_signed_release_verifies_with_the_vendor_key_only_and_any_changed_missing_or_added_file_is_named'])
c(F, 'KRN-TEN-07 KRN-ENT-02', 'The vendor’s package at a customer', OP, 'A package without a licence key.', 'Install it with the form "onprem".', 'It stops before anything is made and says why.', via=S, auto=['LicenceTrustTests.FR_KRN_ENT_02_on_premises_a_licence_verifies_only_with_a_vendor_key_built_into_the_release_and_the_repository_ships_none'])
c(F, 'NFR-20', 'Start the installer twice', OP, 'An installation that runs.', 'Start the same command again.', 'It ends well. Nothing is lost, no key is new.', via=S)
c(F, 'NFR-21', 'Without internet', OP, 'A customer’s own server without internet.', 'Work for a day: people, leave, a pay run, documents.', 'Everything works. Only e-mail to the outside and notices to phones are missing.', via=S, prio='high')
c(F, 'NFR-03', 'One part of the program stops', OP, 'Two servers for the pages, one was stopped.', 'Go on working. // Read the state of the hosting after a month.', 'People go on working. The system was available 99.9 percent of the month.', via=S, d='D25')

F = '24 A customer’s own server'
c(F, 'KRN-ENT-08 ADM-PLT-12', 'A new licence file', HA, 'Version 1 with 20 users. A signed file, version 2, with 25 users.', 'Licence > New licence file. Use this licence.', '"25" stands at the limits at once. Nothing was installed again.', prio='critical', auto=['LicenceTrustTests.FR_KRN_ENT_08_an_administrator_uploads_a_new_licence_file_that_is_in_force_at_the_next_request_even_while_locked', 'licence-file.test.tsx :: is sent as it is, also under a read-only licence, and the new version is named'])
c(F, 'KRN-ENT-08', 'Wrong files', HA, B, 'Hand in: a text file, a changed licence, the old version, a licence for harbour, a licence for the vendor’s servers.', 'Each is refused with its own reason.', area='access', prio='high', auto=['licence-file.test.tsx :: says why a file is refused'])
c(F, 'KRN-ENT-08', 'While locked', HA, 'The licence is locked.', 'Hand in a valid new licence.', 'Everything works at once.', prio='high', auto=['LicenceTrustTests.FR_KRN_ENT_08_an_administrator_uploads_a_new_licence_file_that_is_in_force_at_the_next_request_even_while_locked'])
c(F, 'KRN-TEN-07', 'A second customer', 'Provisioning at Delta Mills', 'Delta Mills works.', 'Create a second customer with a valid licence.', 'Refused: this installation serves exactly one customer.', area='access', auto=['LicenceTrustTests.FR_KRN_TEN_07_on_premises_provisioning_serves_one_customer_and_the_licence_deployment_must_match_the_installation'])
c(F, 'ADM-PLT-12', 'The diagnostic file', HA, 'Delta Mills has people and pay.', 'Licence > Download the diagnostic file. Open it.', 'Versions, licence, health, failed jobs and names of settings. No name, no amount, no password.', area='access', prio='high', auto=['LicenceTrustTests.FR_ADM_PLT_12_the_diagnostic_bundle_lists_versions_licence_health_and_job_failures_without_values_and_is_on_premises_only'])
c(F, 'KRN-ENT-11', 'The connection to the vendor is off', 'Tenant administrators of Delta Mills', 'A new installation.', 'Read "Online licence activation". // Switch it on. // The second administrator approves. // Switch it off.', 'Off at the start. On only after the approval. Off at once.', area='access', prio='high', auto=['S174a2UnitTests.FR_KRN_ENT_11_withdrawing_consent_is_immediate_and_giving_it_is_held'])
c(F, 'KRN-ENT-11', 'What is sent to the vendor', 'Technical person', 'Both settings are on.', 'Look at what is sent in one day.', 'The number and version of the licence, and five counts. No name.', via=S, area='access', auto=['S174a2UnitTests.FR_KRN_ENT_11_an_activation_names_only_the_licence_id_and_version', 'S174a2UnitTests.FR_KRN_ENT_11_a_usage_report_carries_whole_counts_of_known_meters_only'])
c(F, 'ADM-PLT-12 ADM-OPS-09', 'Install an update from the page', HA, 'The package of a new version.', 'Version > hand in the package. // Read the result of the check. // Install.', 'The page checks and installs it.', prio='high', d='D11')

F = '25 Updates and the end of maintenance'
c(F, 'ADM-OPS-09', 'The version page', HA, B, 'Administration > Version.', 'Release 1.9.0, all modules up to date, all 1,262 files unchanged.', auto=['VersionPageTests.FR_ADM_OPS_09_the_version_page_shows_installed_and_shipped_versions_an_update_waiting_and_the_change_log', 'VersionPageTests.FR_ADM_OPS_09_S163a_review_M5_the_installation_check_passes_a_genuine_unsigned_folder_and_names_a_changed_file'])
c(F, 'KRN-ENT-09', 'Maintenance ended before the version', OP, 'Maintenance ended on 20 December 2026. The new version is of 28 December 2026.', 'Install the new version.', 'It stops and names the customer. The old version goes on working.', via=S, prio='high', d='D7')
c(F, 'KRN-ENT-09', 'Maintenance ended long ago', OP, 'Maintenance ended on 1 December 2026.', 'Install the new version. // Work with the old one.', 'It stops. The old version works.', via=S, auto=['LicenceTrustTests.FR_KRN_ENT_09_a_release_newer_than_the_maintenance_date_is_refused_by_the_check_and_by_migrate_and_the_installed_version_keeps_working'])
c(F, 'ADM-OPS-09', 'What the new version brought', HA, 'Version 1.9.0.', 'Read the change log.', 'A text for version 1.9.0 in English and Urdu.', d='D7')
c(F, 'ADM-OPS-09', 'Who may read the version', 'Business user of Delta Mills', B, 'Look for Version in the menu. // Open /settings/version by address.', 'Not in the menu, and refused.', auto=['version.test.tsx :: shows nothing and asks nothing without the licence permission'], **A)
c(F, 'NFR-20', 'An update that fails', OP, 'A customer with data on the old version.', 'Update. Let it fail in the middle. // Go back with the guide.', 'The customer is closed until it is repaired or put back. No line is missing.', via=S, prio='critical', auto=['PutInServiceTests.NFR_17_R_2404_R_2500_a_customer_goes_back_after_a_failed_upgrade_and_a_lost_connection_never_leaves_it_between_two_databases'])

F = '26 Backup and restore'
c(F, 'ADM-DAT-08', 'Back up now', SA, 'Harbour Foods without a backup.', 'Customer > Backups > Back up now. // Press it twice quickly.', 'One backup is made and stands in the history with Sam’s name.', prio='high', auto=['PlatformOperationsTests.FR_ADM_PLT_11_backup_now_runs_in_the_background_and_is_in_the_customers_backup_history'])
c(F, 'ADM-DAT-08 NFR-17', 'Restore for a trial', 'Operator with support', 'A backup of Sample Textiles.', 'Restore it into a new database. // Open "System health" as Tariq.', 'Every table is the same. The page names the day of the trial.', via=S, prio='critical', auto=['ProvisioningAndMigrationTests.FR_ADM_DAT_08_backup_of_one_customer_restores_into_a_new_database_and_verifies', 'S103ReviewFixTests.FR_ADM_DAT_08_restore_drill_verifies_against_the_backup_even_when_the_customer_changed_afterwards'])
c(F, 'ADM-DAT-08', 'A wrong or damaged file', 'Operator with support', 'A backup with one changed byte, and one of Harbour Foods.', 'Restore both as Sample Textiles.', 'Both are refused.', via=S, area='access', prio='high', auto=['S103ReviewFixTests.FR_ADM_DAT_08_restore_refuses_another_customers_file_a_file_without_manifest_a_damaged_file_and_a_customer_database_name'])
c(F, 'ADM-DAT-08', 'No right', PE, B, 'Customer > Backups. // Restore by command with Peter’s code.', 'No button, and the command is refused.', **A)
c(F, 'ADM-DAT-08', 'Backups on a customer’s own server', HA, B, 'System health: start a backup. // Plan one for every night. // Restore one into a sandbox.', 'All three work on the page.', prio='high', d='D10')
c(F, 'NFR-17', 'The server is lost', OP, 'The server of the database is destroyed at 10:00.', 'Bring everything back on another server.', 'At most 15 minutes of work are lost. People work again before 14:00. The files are there.', via=S, prio='critical', d='D25')

F = '27 Speed, safety of the data and the year test'
c(F, 'NFR-01', 'Pages with 50,000 employees', 'HR (Sana)', 'A test customer with 50,000 employees.', 'Open the employee list, the dashboard, a payroll report and the monthly attendance.', 'Each opens within two seconds.', d='D21')
c(F, 'NFR-02', 'The start of a shift', 'Technical person', 'Twenty clock machines, 10,000 punches.', 'Send all punches within 15 minutes.', 'All are stored once. People can go on working.', via=S)
c(F, 'NFR-04', 'The server stops while jobs run', OP, 'A payroll and 100 e-mails are waiting.', 'Stop the worker hard. Start it again.', 'Everything goes on. No amount and no e-mail is missing or double.', via=S, area='concurrency', prio='critical')
c(F, 'NFR-14', 'The parts stay separate', 'Technical person', 'The source code.', 'Run the tests of the structure.', 'No part uses the inside of another one.', via=S, prio='low')
c(F, 'NFR-15', 'A program for an older interface', 'Technical person', B, 'Ask with version 1. // Without a version. // With version 9.', 'The first two are answered and name the version. The last is refused with the list of versions.', via=S, auto=['ApiVersionTests.S153b_NFR_15_FR_KRN_INT_11_a_request_without_a_version_or_with_version_1_is_answered_by_version_1_and_names_it', 'ApiVersionTests.S153b_NFR_15_FR_HRM_API_01_a_version_the_host_does_not_serve_is_refused_with_the_served_versions_before_any_work'])
c(F, 'NFR-19', 'Data goes after its time', 'The program', 'Positions are kept for 3 months. One is 4 months old.', 'Wait for the daily job.', 'The position is gone and the job is written down.', via=S, area='access')
c(F, 'KRN-QAS-01', 'Fourteen months', 'Build team', 'The invented company of the year test.', 'Start the year test. // Break one amount on purpose and start it again.', 'No difference. Then the broken amount is named.', via=S, prio='critical', auto=['YearCycleTests.FR_KRN_QAS_01_no_new_difference_in_fourteen_months', 'YearCycleTests.FR_KRN_QAS_01_a_figure_broken_on_purpose_is_named'])

HOWTO = [
    ('p', 'An automatic test often checks the rule on the server only. It does not replace the case: differences D1 and D2 pass every automatic test and still stop the licensing person on the page.'),
    ('h', 'How to carry out a case'),
    ('p', '1. Prepare the test system once, as in "Base data" below. Install the release package. Do not start the program from the source code, because then its parts have wider rights than at a customer.'),
    ('p', '2. Read "Preparation" and make it true. "Base data." means that nothing more is needed.'),
    ('p', '3. Sign in as the person named under "Role". Two names mean two browsers, one for each.'),
    ('p', '4. Do the steps in their order. "Operator with support" gives a command on the server with the e-mail and the code of the support person.'),
    ('p', '5. Compare with "Expected result". Every word counts. Texts in quotation marks stand on the page.'),
    ('p', '6. Fill in the yellow columns: result (passed, failed, blocked, not run), version, date, your name, a picture or file name as evidence. Never put a password, a key, a link or a code into the evidence.'),
    ('p', '7. Failed: a case about access or security is told to the coordinator only, never written into the repository. For any other case write a fault and put its number into the last column. Cases that are expected to fail are listed below.'),
    ('p', '8. After changing a customer’s address, licence or state wait half a minute before you look.'),
    ('h', 'Order'),
    ('p', 'Critical cases first, then high, medium and low. Do suspending, moving, going back and the clock cases at the end, and only on a test system.'),
    ('h', 'Base data'),
    ('p', 'All names are invented, also the network addresses. The day of the first run was 28 December 2026.'),
    ('t', ['What', 'Value'], [['Vendor', 'Console at console.vendor.example, server "main" in region pk-1, a second server "second" in region pk-2'],
                                 ['Customer 1', 'Sample Textiles, code sample, sample.erp.example, all HR functions, extra: test environments'],
                                 ['Customer 2', 'Harbour Foods, code harbour, harbour.erp.example, HR and payroll, 6 named users, 3 at the same time, 1 company'],
                                 ['Own server', 'Delta Mills, code delta, hr.delta.example, installed with the form "onprem"'],
                                 ['Keys', 'Made for the test: one for licences, one for packs, one for the list of licences taken back'],
                                 ['Server', 'A mail server for tests, a virus scanner, a folder for backups']]),
    ('t', ['Person', 'Role in the console'], [['Olivia Stone', 'Platform administrator'], ['Oscar Dean', 'Platform administrator'], ['Peter Lang', 'Provisioning'], ['Lena Hart', 'Licensing'], ['Sam Reed', 'Support'], ['Rita Moor', 'Read only']]),
    ('t', ['Person', 'Customer and role'], [['Tariq Mehmood', 'Sample Textiles, Tenant Admin'], ['Nora Head', 'Harbour Foods, Tenant Admin'], ['Hana Bright', 'Delta Mills, Tenant Admin'], ['Dana Frost, Paul Green, Sue Hall', 'Console of Delta Mills: platform administrator, provisioning, support']]),
]

GAPS = {}


def g(text, *reqs):
    for r in reqs:
        for x in r.split():
            GAPS[('FR-' if x[:3] in ('KRN', 'ADM', 'HRM', 'XM-') else '') + x] = text


g('Customers with their own server are not in the list (D17).', 'ADM-PLT-01')
g('Everything must be typed again after a wrong licence (D12); the invitation cannot be sent again (D13); no choice of packs (D19).', 'ADM-PLT-02')
g('Asking fails on an installed system (D1); the signed file is refused (D2); no single functions (D6).', 'ADM-PLT-03')
g('Taking back and recording only by command (D18).', 'ADM-PLT-04')
g('', 'ADM-PLT-05 KRN-TEN-11 ADM-PLT-08 ADM-PLT-09 KRN-TEN-12 KRN-TEN-02 KRN-TEN-03 KRN-TEN-04 KRN-TEN-06 KRN-TEN-07')
g('Publishing only by command (D18).', 'ADM-PLT-06')
g('A new installation stays with one administrator (D3).', 'ADM-PLT-10')
g('Asking fails on an installed system (D1); leaving and deleting are missing (D9).', 'ADM-PLT-11')
g('No update from a page (D11).', 'ADM-PLT-12')
g('Two states cannot be reached (D9).', 'KRN-TEN-01')
g('No second copy after the first (D4); names that are also words stop the copy (D5).', 'KRN-TEN-05 KRN-INT-08')
g('Only by command (D18).', 'KRN-TEN-08')
g('Asking fails on an installed system (D1); the customer is not told (D14).', 'KRN-TEN-09')
g('What the editions hold is an example (D22).', 'KRN-ENT-01')
g('', 'KRN-ENT-02 KRN-ENT-03 KRN-ENT-07 KRN-ENT-08 KRN-ENT-11')
g('The end is named one day late (D16); a suspended customer is not told (D14).', 'KRN-ENT-04')
g('A warning that never ends for one company (D16).', 'KRN-ENT-05')
g('Storage in the wrong unit (D8).', 'KRN-ENT-06 ADM-OPS-07')
g('The date of version 1.0.0 is used (D7).', 'KRN-ENT-09')
g('The console refuses files of the signing tool (D2).', 'KRN-ENT-10')
g('No expert is named in the Pakistan pack (D23).', 'KRN-CFG-07')
g('No text for the new version (D7); no update from a page (D11).', 'ADM-OPS-09')
g('Not on the customer’s pages (D10).', 'ADM-DAT-08')
g('Not tried with a real sending service.', 'KRN-NTF-09')
g('Read in the reports of the build team, not measured again.', 'NFR-02 NFR-04 NFR-14 KRN-QAS-01')
g('Some pages need longer with 50,000 employees (D21).', 'NFR-01')
g('Depends on the hosting (D25).', 'NFR-03 NFR-17')
g('A neighbour gets about twice as slow (D24).', 'NFR-09')
g('No speed or errors for each customer (D20).', 'NFR-18')
g('', 'NFR-15 NFR-19 NFR-20 NFR-21 NFR-22')
