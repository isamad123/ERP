# Data classification inventory (GHR-02)

Written from the data design by the architecture test `PrivacyTests` (slice S1.53a, Build item 5); do not edit by hand: run the architecture tests with
`ERP_WRITE_CLASSIFICATION=1` after a design change and commit the result. The test fails when this file and the design differ, when a column whose name
says it is personal has no class and no reviewed reason, or when a classed column is not known to the change log or the generated field catalogue.

Columns: **stored** says how the value sits in its table (`encrypted`: field-level envelope encryption with the customer's key; `plain`: protected by the
database's own storage and backup encryption, PRV-07); **change log** says how the audit log keeps it (`per person`: encrypted with the person's key, made
unreadable by an erasure, spec 03 R-21; `customer key`: salary values encrypted with the customer's key; `changed only`: encrypted columns, and copies on a
table that names no person (R-2281), are recorded as changed without a value; `not audited`: the table's reason is in the design); **default** is what a role without a rule for the field sees (salary is
hidden, GHR-06; personal and restricted values follow each role's field rules, see R-534); **access log** says who masks the value and logs showing it:
`generated` (the generated field catalogue carries the class, so field rules apply and generated reads write `aud.access_log`; `generated, names rule`: a
column that names the person, design key `names`, R-533: a list that shows only names is logged once per user, table and day) or `service` (the value
never leaves through a generated read; its module's purpose-built endpoint masks it and logs a reveal).

| Column | Class | Stored | Change log | Default | Access log |
| --- | --- | --- | --- | --- | --- |
| `cfg.form_drafts.data` | unclassed: an unsaved form of the user, encrypted; deleted with the account by an erasure | encrypted | not audited | not in API | service |
| `hrm.application_answers.value` | personal | plain | per person | role rules | generated |
| `hrm.application_stage_history.reason` | personal | plain | not audited | role rules | generated |
| `hrm.applications.disposition_reason` | personal | plain | per person | role rules | generated |
| `hrm.applications.parsed` | personal | plain | per person | role rules | generated |
| `hrm.assets.recovery_value` | salary | plain | customer key | hidden | generated |
| `hrm.assets.serial` | unclassed: the manufacturer's serial number of a company asset (S1.72d, R-1561): sealed at rest under the customer's key, read only with hrm.assets.read_value and every read logged; it identifies a thing, not a person | encrypted | changed only | not in API | service |
| `hrm.attendance_exceptions.distance_m` | personal | plain | per person | role rules | generated |
| `hrm.attendance_exceptions.file_ids` | personal | plain | per person | role rules | generated |
| `hrm.attendance_exceptions.reason` | personal | plain | per person | role rules | generated |
| `hrm.benefit_claims.amount_approved` | salary | plain | customer key | hidden | generated |
| `hrm.benefit_claims.amount_claimed` | salary | plain | customer key | hidden | generated |
| `hrm.benefit_claims.decision_reason` | restricted | plain | changed only | role rules | generated |
| `hrm.benefit_claims.file_ids` | restricted | plain | changed only | role rules | generated |
| `hrm.benefit_claims.payment_moved_reason` | restricted | plain | changed only | role rules | generated |
| `hrm.benefit_enrollments.employee_premium` | salary | plain | customer key | hidden | generated |
| `hrm.benefit_enrollments.employer_premium` | salary | plain | customer key | hidden | generated |
| `hrm.calibration_adjustments.new_rating` | personal | plain | per person | role rules | generated |
| `hrm.calibration_adjustments.original_rating` | personal | plain | per person | role rules | generated |
| `hrm.calibration_adjustments.reason` | personal | plain | per person | role rules | generated |
| `hrm.candidate_accounts.credential` | restricted | plain | per person | role rules | generated |
| `hrm.candidates.city` | personal | plain | per person | role rules | generated |
| `hrm.candidates.email` | personal | plain | per person | role rules | generated |
| `hrm.candidates.first_name` | personal | plain | per person | role rules | generated, names rule |
| `hrm.candidates.last_name` | personal | plain | per person | role rules | generated, names rule |
| `hrm.candidates.national_id` | restricted | encrypted | changed only | role rules | service |
| `hrm.candidates.national_id_kind` | restricted | plain | per person | role rules | generated |
| `hrm.candidates.national_id_last4` | restricted | plain | per person | role rules | generated |
| `hrm.candidates.phone` | personal | plain | per person | role rules | generated |
| `hrm.candidates.profile` | personal | plain | per person | role rules | generated |
| `hrm.card_statement_lines.amount` | salary | plain | customer key | hidden | generated |
| `hrm.case_notes.body` | unclassed: as hrm.cases.summary: a case note's text, also covered by the note's hash chain (S1.72a, R-1194, R-1202) | encrypted | not audited | not in API | service |
| `hrm.cases.summary` | unclassed: what an employee-relations case is about (S1.72a, R-1202): sealed at rest under the customer's key and answered only to the case's declared members and designated auditors, every read access-logged (BR-14); no role reads a case, so a field class (which field security applies to role reads) would decide nothing; kept with the case (category cases, R-1200) | encrypted | changed only | not in API | service |
| `hrm.change_requests.current_snapshot` | personal | plain | per person | role rules | generated |
| `hrm.change_requests.proposed` | personal | plain | per person | role rules | generated |
| `hrm.check_ins.agenda` | personal | plain | per person | role rules | generated |
| `hrm.check_ins.notes` | personal | plain | per person | role rules | generated |
| `hrm.company_contribution_workers.share_amount` | salary | plain | customer key | hidden | generated |
| `hrm.company_contribution_workers.wages` | salary | plain | customer key | hidden | generated |
| `hrm.compensation_assignments.gross_amount` | salary | plain | customer key | hidden | generated |
| `hrm.compensation_lines.amount` | salary | plain | customer key | hidden | generated |
| `hrm.compensation_lines.percent` | salary | plain | customer key | hidden | generated |
| `hrm.duty_requests.file_ids` | personal | plain | per person | role rules | generated |
| `hrm.early_salary_releases.cap_amount` | salary | plain | customer key | hidden | generated |
| `hrm.early_salary_releases.paid_amount` | salary | plain | customer key | hidden | generated |
| `hrm.early_salary_releases.projected_deductions` | salary | plain | customer key | hidden | generated |
| `hrm.early_salary_releases.projected_gross` | salary | plain | customer key | hidden | generated |
| `hrm.early_salary_releases.projected_net` | salary | plain | customer key | hidden | generated |
| `hrm.early_salary_releases.provisional_contributions` | salary | plain | customer key | hidden | generated |
| `hrm.early_salary_releases.provisional_tax` | salary | plain | customer key | hidden | generated |
| `hrm.early_salary_releases.share_percent` | salary | plain | customer key | hidden | generated |
| `hrm.early_salary_transactions.amount` | salary | plain | not audited | hidden | generated |
| `hrm.employee_bank_accounts.account_number` | personal | encrypted | changed only | role rules | service |
| `hrm.employee_bank_accounts.account_title` | personal | plain | per person | role rules | generated |
| `hrm.employee_bank_accounts.iban` | personal | encrypted | changed only | role rules | service |
| `hrm.employee_letters.data` | personal | plain | per person | role rules | generated |
| `hrm.employment_events.changes` | salary | plain | customer key | hidden | generated |
| `hrm.employment_events.notes` | restricted | plain | per person | role rules | generated |
| `hrm.employment_statutory_registrations.registration_no` | personal | encrypted | changed only | role rules | service |
| `hrm.expense_claim_lines.amount` | salary | plain | customer key | hidden | generated |
| `hrm.expense_claim_lines.approved_amount` | salary | plain | customer key | hidden | generated |
| `hrm.expense_claim_lines.original_amount` | salary | plain | customer key | hidden | generated |
| `hrm.expense_claims.advance_applied_total` | salary | plain | customer key | hidden | generated |
| `hrm.expense_claims.approved_total` | salary | plain | customer key | hidden | generated |
| `hrm.expense_claims.company_paid_total` | salary | plain | customer key | hidden | generated |
| `hrm.expense_claims.total_amount` | salary | plain | customer key | hidden | generated |
| `hrm.feedback_entries.body` | personal | plain | not audited | role rules | generated |
| `hrm.field_duty_assignments.area_point` | unclassed: the centre of an area where field duty is allowed (S1.67a), a workplace, not a person's position; sealed at rest, never answered or logged | encrypted | changed only | not in API | service |
| `hrm.final_settlement_items.amount` | salary | plain | customer key | hidden | generated |
| `hrm.final_settlement_lines.amount` | salary | plain | customer key | hidden | generated |
| `hrm.final_settlement_lines.basis` | salary | plain | customer key | hidden | generated |
| `hrm.final_settlement_lines.steps` | salary | plain | customer key | hidden | generated |
| `hrm.final_settlements.net_amount` | salary | plain | customer key | hidden | generated |
| `hrm.form_responses.answers` | personal | plain | per person | role rules | generated |
| `hrm.form_responses.respondent_employment_id` | restricted | plain | per person | role rules | generated |
| `hrm.form_responses.score` | personal | plain | per person | role rules | generated |
| `hrm.geo_fences.geometry` | unclassed: a workplace boundary (S1.64a, R-791), not a person's position: sealed at rest, answered only to fence readers, never logged; the change log keeps the sealed value | encrypted | changed only | not in API | service |
| `hrm.headcount_plan_lines.line_budget` | salary | plain | customer key | hidden | generated |
| `hrm.headcount_plans.budget_amount` | salary | plain | customer key | hidden | generated |
| `hrm.helpdesk_messages.body` | unclassed: what an employee and HR wrote to each other on a helpdesk ticket (S1.72c, R-1451): sealed at rest under the customer's key and answered only to the requester and the agents of the ticket's queue (an internal note never to the requester), so no field class applies; kept with the ticket (category helpdesk) | encrypted | not audited | not in API | service |
| `hrm.helpdesk_ratings.comment` | unclassed: the requester's own words on a satisfaction answer (S1.72c, R-1451): sealed under the customer's key and answered to the agents' managers in the helpdesk report only as a count, never as text | encrypted | not audited | not in API | service |
| `hrm.id_cards.file_id` | personal | plain | per person | role rules | generated |
| `hrm.improvement_plan_items.note` | personal | plain | per person | role rules | generated |
| `hrm.improvement_plan_items.title` | personal | plain | per person | role rules | generated |
| `hrm.improvement_plans.outcome` | personal | plain | per person | role rules | generated |
| `hrm.improvement_plans.outcome_note` | personal | plain | per person | role rules | generated |
| `hrm.improvement_plans.reason` | personal | plain | per person | role rules | generated |
| `hrm.increment_cycles.budget_amount` | salary | plain | customer key | hidden | generated |
| `hrm.increment_proposals.compa_ratio` | salary | plain | customer key | hidden | generated |
| `hrm.increment_proposals.current_amount` | salary | plain | customer key | hidden | generated |
| `hrm.increment_proposals.proposed_amount` | salary | plain | customer key | hidden | generated |
| `hrm.increment_proposals.proposed_percent` | salary | plain | customer key | hidden | generated |
| `hrm.increment_proposals.rating` | personal | plain | per person | role rules | generated |
| `hrm.increment_proposals.suggested_percent` | salary | plain | customer key | hidden | generated |
| `hrm.kiosk_pins.pin_hash` | restricted | plain | not audited | role rules | generated |
| `hrm.learning_records.certificate_file_id` | personal | plain | not audited | role rules | generated |
| `hrm.leave_requests.file_ids` | personal | plain | per person | role rules | generated |
| `hrm.liability_accruals.balance` | salary | plain | not audited | hidden | generated |
| `hrm.liability_accruals.basis` | salary | plain | not audited | hidden | generated |
| `hrm.liability_accruals.movement` | salary | plain | not audited | hidden | generated |
| `hrm.loan_installments.interest_amount` | salary | plain | customer key | hidden | generated |
| `hrm.loan_installments.principal_amount` | salary | plain | customer key | hidden | generated |
| `hrm.loan_transactions.amount` | salary | plain | not audited | hidden | generated |
| `hrm.loans.principal` | salary | plain | customer key | hidden | generated |
| `hrm.location_evidence.grid_cell` | personal | plain | not audited | role rules | generated |
| `hrm.location_evidence.position` | restricted | encrypted | not audited | role rules | service |
| `hrm.location_evidence.reason` | personal | plain | not audited | role rules | generated |
| `hrm.offer_lines.amount` | salary | plain | customer key | hidden | generated |
| `hrm.offers.decline_reason` | personal | plain | per person | role rules | generated |
| `hrm.offers.end_reason` | personal | plain | per person | role rules | generated |
| `hrm.offers.evidence` | restricted | plain | per person | role rules | generated |
| `hrm.offers.terms_text` | personal | plain | per person | role rules | generated |
| `hrm.parallel_run_differences.difference` | salary | plain | customer key | hidden | generated |
| `hrm.parallel_run_differences.hints` | salary | plain | customer key | hidden | generated |
| `hrm.parallel_run_differences.legacy_amount` | salary | plain | customer key | hidden | generated |
| `hrm.parallel_run_differences.our_amount` | salary | plain | customer key | hidden | generated |
| `hrm.parallel_run_lines.difference` | salary | plain | not audited | hidden | generated |
| `hrm.parallel_run_lines.legacy_amount` | salary | plain | not audited | hidden | generated |
| `hrm.parallel_run_lines.new_amount` | salary | plain | not audited | hidden | generated |
| `hrm.parallel_runs.file_id` | personal | plain | changed only | role rules | generated |
| `hrm.parallel_runs.summary` | salary | plain | customer key | hidden | generated |
| `hrm.parallel_runs.tolerance` | salary | plain | customer key | hidden | generated |
| `hrm.pay_groups.approval_threshold` | salary | plain | customer key | hidden | generated |
| `hrm.pay_inputs.amount` | salary | plain | customer key | hidden | generated |
| `hrm.pay_result_lines.amount` | salary | plain | customer key | hidden | generated |
| `hrm.pay_result_lines.rate` | salary | plain | customer key | hidden | generated |
| `hrm.pay_result_lines.units` | salary | plain | customer key | hidden | generated |
| `hrm.pay_results.deductions` | salary | plain | customer key | hidden | generated |
| `hrm.pay_results.employer_cost` | salary | plain | customer key | hidden | generated |
| `hrm.pay_results.gross` | salary | plain | customer key | hidden | generated |
| `hrm.pay_results.net` | salary | plain | customer key | hidden | generated |
| `hrm.pay_results.separate_tax` | salary | plain | customer key | hidden | generated |
| `hrm.pay_results.separate_taxed_income` | salary | plain | customer key | hidden | generated |
| `hrm.pay_results.tax_ytd` | salary | plain | customer key | hidden | generated |
| `hrm.pay_results.taxable_income_ytd` | salary | plain | customer key | hidden | generated |
| `hrm.pay_run_employees.snapshot` | salary | plain | customer key | hidden | generated |
| `hrm.pay_traces.trace` | restricted | plain | not audited | role rules | service |
| `hrm.payment_batches.total_amount` | salary | plain | customer key | hidden | generated |
| `hrm.payment_lines.account_number` | personal | encrypted | changed only | role rules | service |
| `hrm.payment_lines.account_title` | personal | plain | changed only | role rules | generated |
| `hrm.payment_lines.amount` | salary | plain | customer key | hidden | generated |
| `hrm.payment_lines.iban` | personal | encrypted | changed only | role rules | service |
| `hrm.payslip_passwords.secret` | personal | encrypted | changed only | role rules | service |
| `hrm.person_addresses.address` | personal | plain | per person | role rules | generated |
| `hrm.person_contacts.value` | personal | plain | per person | role rules | generated |
| `hrm.person_identifiers.value` | personal | encrypted | changed only | role rules | service |
| `hrm.person_identifiers.value_last4` | personal | plain | per person | role rules | generated |
| `hrm.person_relations.date_of_birth` | personal | plain | per person | role rules | generated |
| `hrm.person_relations.full_name` | personal | plain | per person | role rules | generated, names rule |
| `hrm.person_relations.gender` | personal | plain | per person | role rules | generated |
| `hrm.person_relations.identifier` | personal | encrypted | changed only | role rules | service |
| `hrm.person_relations.phone` | personal | plain | per person | role rules | generated |
| `hrm.persons.date_of_birth` | personal | plain | per person | role rules | generated |
| `hrm.persons.father_or_spouse_name` | personal | plain | per person | role rules | generated, names rule |
| `hrm.persons.first_name` | personal | plain | per person | role rules | generated, names rule |
| `hrm.persons.last_name` | personal | plain | per person | role rules | generated, names rule |
| `hrm.persons.middle_name` | personal | plain | per person | role rules | generated, names rule |
| `hrm.persons.name_local` | personal | plain | per person | role rules | generated, names rule |
| `hrm.persons.photo_file_id` | personal | plain | per person | role rules | generated |
| `hrm.persons.religion` | personal | plain | per person | role rules | generated |
| `hrm.poll_holds.choices` | unclassed: the choices of one anonymous vote waiting for its poll to close (R-1570): sealed; no voter | encrypted | not audited | not in API | service |
| `hrm.previous_employer_income.file_id` | personal | plain | per person | role rules | generated |
| `hrm.previous_employer_income.tax_deducted` | salary | plain | customer key | hidden | generated |
| `hrm.previous_employer_income.taxable_income` | salary | plain | customer key | hidden | generated |
| `hrm.provident_fund_ledger.amount` | salary | plain | not audited | hidden | generated |
| `hrm.reference_checks.result_summary` | restricted | plain | per person | role rules | generated |
| `hrm.reference_checks.subject_contact` | restricted | encrypted | changed only | role rules | service |
| `hrm.regularization_requests.file_ids` | personal | plain | per person | role rules | generated |
| `hrm.retro_adjustments.amount` | salary | plain | customer key | hidden | generated |
| `hrm.review_assignments.reviewer_employment_id` | restricted | plain | per person | role rules | generated |
| `hrm.review_participants.final_rating` | personal | plain | per person | role rules | generated |
| `hrm.review_participants.final_score` | personal | plain | per person | role rules | generated |
| `hrm.salary_structure_components.default_amount` | salary | plain | customer key | hidden | generated |
| `hrm.salary_structure_components.default_percent` | salary | plain | customer key | hidden | generated |
| `hrm.separations.exit_reason_code` | restricted | plain | per person | role rules | generated |
| `hrm.separations.is_rehire_eligible` | restricted | plain | per person | role rules | generated |
| `hrm.separations.reason_note` | restricted | plain | per person | role rules | generated |
| `hrm.separations.rehire_note` | restricted | plain | per person | role rules | generated |
| `hrm.statutory_returns.figures` | salary | plain | not audited | hidden | generated |
| `hrm.statutory_returns.file_id` | personal | plain | not audited | role rules | generated |
| `hrm.succession_candidates.note` | personal | plain | per person | role rules | generated |
| `hrm.succession_candidates.readiness` | personal | plain | per person | role rules | generated |
| `hrm.survey_holds.answers` | unclassed: the answers of one anonymous sheet waiting for its survey to close (S1.72c, R-1566, R-1570): sealed so a deleted or backed-up hold shows no answer without the key; no person, user, token or time of day | encrypted | not audited | not in API | service |
| `hrm.survey_holds.segment` | unclassed: the one segment code of a held anonymous sheet (R-1570): sealed with the sheet | encrypted | not audited | not in API | service |
| `hrm.talent_placements.performance_band` | personal | plain | per person | role rules | generated |
| `hrm.talent_placements.potential_band` | personal | plain | per person | role rules | generated |
| `hrm.talent_placements.reason` | personal | plain | per person | role rules | generated |
| `hrm.talent_pool_members.note` | personal | plain | per person | role rules | generated |
| `hrm.talent_pool_members.removed_reason` | personal | plain | per person | role rules | generated |
| `hrm.tasks.assigned_point` | unclassed: a task's workplace (S1.67a, R-791 pattern): where the work is to be done, not a person's position; sealed at rest, answered only to people who see the task, never logged | encrypted | changed only | not in API | service |
| `hrm.tax_declaration_lines.declared_amount` | salary | plain | customer key | hidden | generated |
| `hrm.tax_declaration_lines.declared_units` | salary | plain | customer key | hidden | generated |
| `hrm.tax_declaration_lines.verified_amount` | salary | plain | customer key | hidden | generated |
| `hrm.tax_declaration_lines.verified_units` | salary | plain | customer key | hidden | generated |
| `hrm.tax_election_years.tax` | salary | plain | customer key | hidden | generated |
| `hrm.tax_election_years.taxable_income` | salary | plain | customer key | hidden | generated |
| `hrm.tax_elections.file_ids` | personal | plain | per person | role rules | generated |
| `hrm.taxpayer_class_records.other_income` | salary | plain | not audited | hidden | generated |
| `hrm.taxpayer_class_records.salary_income` | salary | plain | not audited | hidden | generated |
| `hrm.taxpayer_class_records.salary_share` | salary | plain | not audited | hidden | generated |
| `hrm.trail_points.position` | restricted | encrypted | not audited | role rules | service |
| `hrm.training_bonds.bond_amount` | salary | plain | customer key | hidden | generated |
| `hrm.training_bonds.recovered_amount` | salary | plain | customer key | hidden | generated |
| `hrm.travel_advance_entries.amount` | salary | plain | not audited | hidden | generated |
| `hrm.travel_requests.advance_approved` | salary | plain | customer key | hidden | generated |
| `hrm.travel_requests.advance_requested` | salary | plain | customer key | hidden | generated |
| `hrm.travel_requests.estimated_cost` | salary | plain | customer key | hidden | generated |
| `iam.devices.model` | personal | plain | not audited | role rules | generated |
| `iam.devices.risk_signals` | personal | plain | not audited | role rules | generated |
| `iam.maker_checker_requests.payload` | personal | plain | changed only | role rules | generated |
| `iam.mfa_devices.secret` | unclassed: an authenticator secret, never shown or exported | encrypted | changed only | not in API | service |
| `ntf.outbound_messages.secret` | unclassed: a one-time secret of an e-mail (sign-in link or code), never shown | encrypted | not audited | not in API | service |
| `ntf.push_tokens.token` | unclassed: a push provider's token (S1.61b), sealed and read only by the push sender; never answered, logged, audited or exported | encrypted | not audited | not in API | service |
| `org.company_bank_accounts.account_number` | unclassed: a company's account, not a person's | encrypted | changed only | not in API | service |
| `org.company_bank_accounts.iban` | unclassed: a company's account, not a person's | encrypted | changed only | not in API | service |
| `org.company_registrations.value` | unclassed: a company's registration number, not a person's | encrypted | changed only | not in API | service |
| `wf.workflow_history.details` | personal | plain | not audited | role rules | generated |
| `wf.workflow_instances.context` | personal | plain | changed only | role rules | generated |
