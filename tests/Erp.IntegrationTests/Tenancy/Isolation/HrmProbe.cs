using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// The cross-customer probe of the purpose-built HR endpoints (slice S1.20a onward, <c>HrmEndpointMetadata</c>). Each customer
/// gets fresh material made through its own API: a person with an identifier, contact, address, relation and qualification, a
/// second person, and a third with the first one's name and birth date sent to the duplicate review; from S1.20b two hired
/// employments, the first linked to a user; from S1.20c a second company, a former employment, a contract and a probation; from S1.20d a
/// payment account and a statutory registration of the first employment; from S1.23a a probation policy assigned to permanent employees
/// (made before the hires, so the first employment's probation comes from it) and a second policy with a draft; from S1.34a a pay group
/// with the periods of a tax year; from S1.32a a leave type and an opening balance of the first employment; from S1.32b a leave policy, a draft and an approved request, a year-end preview and the former employment moved to the second company; from S1.29b an attendance policy, a processed day with a worked-out overtime entry and a penalty (S1.29a's engine routes need nothing more: the first employment's days are processed, read and explained by id, the exception queue lists B's own); from S1.31 an employment in the pay group, a pay period locked by a calculated run and a waiting adjustment. Then, as for
/// From S1.35a a one-time component, a created run of the fourth pay period with a pending input of the S1.31 employment, and a fifth period with no run. From S1.42 an expense category,
/// a draft claim and a submitted claim (made by someone else, so the probe may decide it) of the S1.31 employment. From S1.50a a course, an open and a planned session, a seat and a learning record of that employment. From S1.49a a published appraisal form, an open and a draft cycle with their participants, and a draft and an approved goal of the S1.31 employment. Then, as for
/// the other probes:
/// <list type="number">
/// <item>B's host and token aimed at A's ids, with and without headers naming A: actions on A's records are 404; creates and lists
/// answer B's own data only; never 5xx; nothing of A's in any answer.</item>
/// <item>Crossed host and token, missing or forged token: 401; unknown host: 404.</item>
/// <item>A's database is unchanged; then a positive control on A's own host shows the endpoint works for A.</item>
/// </list>
/// </summary>
public sealed partial class HrmProbe(IsolationFixture fx, WebApplication app)
{
    private static readonly string[] CloneColumns = ["employeeNo"];
    /// <summary>G34: the probe user's own seat in a session that is over (feedback is the participant's alone), an id worked out from their employment.</summary>
    private static Guid ProbeOwnSeat(Guid employment) => ProbeCard(employment, "own-seat");

    /// <summary>S1.75c: the id of the first installment of a probe loan, derived from the loan's id so a route can name it (the isolation suite reads no ids back).</summary>
    /// <summary>S1.75c: the id of an active loan of the probe token's own employment (a change request is made by the borrower), derived from that employment's id.</summary>
    private static Guid ProbeOwnLoan(Guid employment) => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes("probe-own-loan:" + employment.ToString("N"))).AsSpan(0, 16));

    /// <summary>S1.75d: a deterministic id of the probe's card and travel statement material, so the routes need no extra material field.</summary>
    private static Guid ProbeCard(Guid seed, string tag) => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes("probe-card:" + tag + ":" + seed.ToString("N"))).AsSpan(0, 16));

    /// <summary>S1.75d: a travel request as the screen sends it.</summary>
    private static object ProbeTrip(Guid? employment) => new
    {
        employmentId = employment, purpose = "Probe", startDate = "2025-01-02", endDate = "2025-01-03", estimatedCost = 10m, advanceRequested = 5m,
        legs = new[] { new { fromPlace = "A", toPlace = "B", travelOn = "2025-01-02", mode = "road" } },
    };

    private static Guid ProbeInstallment(Guid loan) => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes("probe-installment:" + loan.ToString("N"))).AsSpan(0, 16));

    private static readonly string PushSecret = "probe-" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<Guid, string> pushSecrets = [];
    private static string packId = string.Empty; // the pack probe's published pack (the same for every run of the fixture)

    private sealed record Material(
        Guid Person, long PersonVersion, Guid Into, Guid Identifier, long IdentifierVersion, Guid Contact, long ContactVersion, Guid Address, long AddressVersion,
        Guid Relation, long RelationVersion, Guid Qualification, long QualificationVersion, Guid Case, long CaseVersion, string PersonNo,
        Hire Org, Guid Employment, long EmploymentVersion, Guid Unlinked, long UnlinkedVersion, Guid FreeUser,
        Hire To, Guid Former, Guid Contract, long ContractVersion, long ProbationVersion, Guid BankAccount, Guid Registration, long RegistrationVersion,
        Guid Position, long PositionVersion,
        Guid Policy, long PolicyVersion, Guid DraftPolicy, long DraftPolicyVersion, Guid Draft, long DraftVersion, DateOnly SetFrom,
        Guid Punching, Guid Location, string QrCode, string Badge,
        Guid PayGroup, long PayGroupVersion, Guid Period, long PeriodVersion, string PeriodCutOff,
        Guid Shift, long ShiftVersion, Guid Roster, long RosterVersion,
        Guid Component, long ComponentVersion, Guid Structure, long StructureVersion,
        Guid PushDevice, long PushDeviceVersion, Guid PullDevice, Guid Map, long MapVersion, Guid RemovalMap, long RemovalMapVersion, Guid Unmapped, long UnmappedVersion, string MapNo,
        Guid LeaveType, long LeaveTypeVersion, Guid LeaveEntry,
        Guid LeaveDraft, long LeaveDraftVersion, Guid LeaveApproved, Guid YearEndRun, Guid ToLeaveType, Guid Mover,
        Guid Overtime, Guid Penalty, Guid LockedPeriod, Guid LockRun, Guid Adjustment, Guid LockedEmployment, DateOnly LockedStart,
        Guid OneTime, Guid PayRun, Guid PayRunPeriod, Guid FreePeriod, Guid PayInput, Guid WaitingInput,
        Guid Category, string ClaimCurrency, Guid Claim, long ClaimVersion, Guid WaitingClaim, Guid WaitingLine,
        Guid LoanType, long LoanTypeVersion, Guid LoanPolicy, Guid LoanDeduction, Guid LoanEmployment, Guid LoanApproved, Guid LoanActive,
        Guid Course, Guid Session, long SessionVersion, Guid Enrolment, Guid LearningRecord, Guid PlannedSession, Guid HeldSession, Guid HeldEnrolment,
        Guid DocRead, Guid DocSubmit, Guid DocVerify, Guid DocReject, Guid DocRemove, string DocType, long DocTypeVersion,
        Guid FormDraftForm, long FormDraftFormVersion, Guid FormDraft, long FormDraftVersion, Guid FormActiveForm, long FormActiveFormVersion, Guid FormActive, Guid FormResponse, long FormResponseVersion,
        Guid LetterRead, Guid LetterSubmit, Guid LetterIssue, Guid LetterCancel, Guid LetterAck, Guid LetterWords, string LetterType, long LetterTypeVersion, Guid LetterEvent,
Guid Cycle, long CycleVersion, Guid DraftCycle, long DraftCycleVersion, Guid Participant, long ParticipantVersion, Guid Goal, long GoalVersion, Guid AgreedGoal, long AgreedGoalVersion, Guid LateEmployment, Guid PerfEmployment, Guid ExcludedParticipant, Guid AppraisalForm,
        Guid CkTemplate, long CkTemplateVersion, Guid CkRetire, Guid CkChecklist, Guid CkCancel, Guid CkClaim, Guid CkDone, Guid CkNa, Guid CkWaive, Guid CkEmployment,
        Guid PubRead, Guid PubWithdraw, Guid PubNewVersion, Guid PubAck, Guid PubUpdate, Guid PubPublish,
        Guid SepNew, Guid SepRead, Guid SepReverse, long SepReverseVersion, Guid SepExit, long SepExitVersion, Guid SepProbation,
        Guid SvcHandle, Guid SvcCancel,
        Guid CplObligation, long CplObligationVersion, Guid CplRetire, Guid CplFile, long CplFileVersion, Guid CplFileProof, Guid CplNa, long CplNaVersion, Guid CplAssign, long CplAssignVersion, Guid CplTemplate, long CplTemplateVersion, Guid CplTemplateRetire,
        Guid TrainingRule, long TrainingRuleVersion, Guid TrainingRequirement, Guid TrainingWaive, Guid TrainingRuleOff,
        Guid RvCycle, Guid RvParticipant, Guid RvRater, Guid RvProposed, Guid RvCancel, Guid RvSignParticipant, Guid RvSigned,
        Guid CompGrade,
        Guid BondRead, Guid BondWaive,
        Guid OwnAccount);

    /// <summary>Where the probe hires (slice S1.20b): an org unit of a company and that company's branch.</summary>
    private sealed record Hire(Guid Company, Guid OrgUnit, Guid Branch);

    /// <summary>A required-training rule for the people of the probe's own unit only (a customer's cases share one company, so a rule for everyone would make an item per person of every case: millions of rows).</summary>
    private static object UnitRule(Guid unit) => new { conditions = new[] { new { attribute = "unit", @operator = "equals", values = new[] { unit } } } };

    private static string OwnBankRequest { get; } = Json(new { changes = new[] { new { action = "add", paymentMode = "cheque", splitKind = "percent", splitValue = 10m } }, reason = "probe" });

    public async Task<IReadOnlyList<string>> RunAsync(ApiEndpoint endpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var failures = new List<string>();
        var tokenA = fx.Tenancy.Token(fx.CodeA);
        var tokenB = fx.Tenancy.Token(fx.CodeB);
        packId = await PackProbe.PublishedPackAsync(fx.Tenancy);
        var a = await MaterialAsync(fx.HostA, tokenA, ct);
        await MaterialAsync(fx.HostB, tokenB, ct); // B's own records, so B's calls have real rows of their own to hit
        var markers = new[] { a.Person, a.Into, a.Identifier, a.Contact, a.Address, a.Relation, a.Qualification, a.Case, a.Employment, a.Unlinked, a.Former, a.Contract, a.To.Company, a.BankAccount, a.Registration, a.Position, a.Policy, a.DraftPolicy, a.Draft, a.PayGroup, a.Period, a.Punching, a.Location, a.Shift, a.Roster, a.PushDevice, a.PullDevice, a.Map, a.RemovalMap, a.Unmapped, a.LeaveType, a.LeaveEntry, a.LeaveDraft, a.LeaveApproved, a.YearEndRun, a.ToLeaveType, a.Mover, a.Component, a.Structure, a.Overtime, a.Penalty, a.LockedPeriod, a.LockRun, a.Adjustment, a.LockedEmployment, a.OneTime, a.PayRun, a.PayInput, a.WaitingInput, a.LoanType, a.LoanEmployment, a.LoanApproved, a.LoanActive, a.Category, a.Claim, a.WaitingClaim, a.WaitingLine, a.Course, a.Session, a.Enrolment, a.LearningRecord, a.PlannedSession, a.HeldSession, a.HeldEnrolment, a.PubRead, a.PubWithdraw, a.PubNewVersion, a.PubAck, a.PubUpdate, a.PubPublish, a.CkTemplate, a.CkChecklist, a.CkEmployment, a.Cycle, a.DraftCycle, a.Participant, a.Goal, a.AgreedGoal, a.PerfEmployment, a.ExcludedParticipant, a.LateEmployment, a.SvcHandle, a.SvcCancel, a.CplObligation, a.CplRetire, a.CplFile, a.CplNa, a.CplAssign, a.CplTemplate, a.CplTemplateRetire, a.TrainingRule, a.TrainingRequirement, a.TrainingWaive, a.TrainingRuleOff, a.CompGrade, a.BondRead, a.BondWaive, a.OwnAccount }.Select(g => g.ToString()).ToList(); // person numbers repeat across customers, so ids only
        var method = new HttpMethod(endpoint.Method);
        var (path, body) = Target(endpoint, a);
        if (endpoint.Pattern == "/api/hrm/pay-runs/{id:guid}/cancel-calculation")
        {
            // S1.35b: A's own calculation is asked first (its lanes wait in A's job queue; no worker runs here), so the positive control has one to cancel.
            var asked = await SendAsync(fx.HostA, tokenA, HttpMethod.Post, $"/api/hrm/pay-runs/{a.PayRun}/calculate", Json(new { acceptOpenItems = true }), hints: false, ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        }
        else if (TalentRoute(endpoint.Pattern))
        {
            // S1.73c, S1.73d: A's colleague who reports to the token user, A's signed-off participant, plans, headcount plan and successors (through A's API or SQL); the other customer's calls name A's ids.
            var made = await TalentSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (endpoint.Pattern == "/api/hrm/me/bank-accounts/requests/{id:guid}/withdraw")
        {
            // G4: A's token user asks for a change of their own account; the other customer's calls name that request.
            var asked = await SendAsync(fx.HostA, tokenA, HttpMethod.Post, "/api/hrm/me/bank-accounts/requests", OwnBankRequest, hints: false, ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            var request = JsonDocument.Parse(asked.Body).RootElement.GetProperty("requestId").GetGuid();
            markers.Add(request.ToString());
            path = $"/api/hrm/me/bank-accounts/requests/{request}/withdraw";
        }
        else if (endpoint.Pattern is "/api/hrm/leave-year-end-runs/preparations/{id:guid}" or "/api/hrm/leave-postings/{id:guid}")
        {
            // CR-230: A starts the work for its own company (it waits in A's job queue; no worker runs here) and follows it; the other customer's calls name A's run.
            var yearEnd = endpoint.Pattern.Contains("preparations", StringComparison.Ordinal);
            var asked = await SendAsync(fx.HostA, tokenA, HttpMethod.Post, yearEnd ? "/api/hrm/leave-year-end-runs/prepare" : "/api/hrm/leave-postings",
                yearEnd ? Json(new { companyId = a.Org.Company, leaveYear = 2024 }) : Json(new { companyId = a.Org.Company, kind = "expiry" }), hints: false, ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            var run = JsonDocument.Parse(asked.Body).RootElement.GetProperty("jobRunId").GetGuid();
            markers.Add(run.ToString());
            path = (yearEnd ? "/api/hrm/leave-year-end-runs/preparations/" : "/api/hrm/leave-postings/") + run;
        }
        else if (endpoint.Pattern == "/api/hrm/pay-results/{id:guid}/trace")
        {
            // S1.35b: a result of A's run with its trace, written as the engine writes them (no worker runs here); the trace's id is A's result.
            var result = await TraceRowAsync(a, ct);
            markers.Add(result.ToString());
            path = $"/api/hrm/pay-results/{result}/trace";
        }

        else if (endpoint.Pattern.StartsWith("/api/hrm/journals/", StringComparison.Ordinal) && (endpoint.Pattern.EndsWith("/file", StringComparison.Ordinal) || endpoint.Pattern.EndsWith("/reverse", StringComparison.Ordinal) || endpoint.Pattern == "/api/hrm/journals/exports" && endpoint.Method == "POST")
            || endpoint.Pattern == "/api/hrm/pay-runs/{id:guid}/journal/export")
        {
            // S1.45: A has an accounting event, the customer's mapping, and for the file and the reversal an export of it; the other customer's calls name A's ids.
            var journal = await JournalSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(journal.Markers);
            path = journal.Path;
            body = journal.Body ?? body;
        }
        else if (CompanyFundRoutes.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            // S1.54d: A's company fund (policy, TEST table, proof file and a year in the status the action needs), A's tax elections and class records (made by SQL as
            // somebody else than the token user, so the token user may approve, verify or decide); the other customer's calls name A's ids.
            var made = await CompanyFundSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (PrivacyRoutes.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            // S1.53a: the person of A's unlinked employment (never the token user, who may not handle their own request) and, for completing, an approved erasure of
            // that person written by SQL with nothing allowed in its plan (so completing changes nothing but the request); the other customer's calls name A's ids.
            var made = await PrivacySetupAsync(a, endpoint, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body ?? body;
        }
        else if (SiteRoute(endpoint.Pattern))
        {
            // S1.64a: A's attendance site on a location of its own, with a fence and an applicability row where the action works on them (made through A's API, so the
            // boundary is sealed with A's key); the record routes are re-pointed at them, the lists and creates name A's company.
            var made = await SiteSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (LocationRoute(endpoint.Pattern))
        {
            // S1.64b: the token user's own notice, locations and exceptions (A's notice published through A's API, a returned review of the token user's punch staged by SQL),
            // HR's notices, indicators and simulator of A's company; the phone punch is sent by the token user's phone (device-bound sessions in both customers) with a key.
            var made = await LocationSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
            if (endpoint.Pattern == "/api/hrm/attendance/mobile-punches")
            {
                tokenA = await PhoneTokenAsync(fx.CodeA, ct);
                tokenB = await PhoneTokenAsync(fx.CodeB, ct);
            }
        }
        else if (endpoint.Method + " " + endpoint.Pattern == "PUT /api/hrm/me/change-requests/{id:guid}")
        {
            // G14: the token user's own change, sent back (asked through A's API, returned by SQL as the engine leaves it); the other customer's call names A's id.
            var made = await SendAsync(fx.HostA, tokenA, HttpMethod.Post, "/api/hrm/me/change-requests", Json(new { kind = "address", proposed = new { kind = "current", address = new { line1 = "1 Probe Road", city = "Lahore" } } }), hints: false, ct);
            Assert.True((int)made.Status is 200 or 201 or 202, made.Body);
            var change = JsonDocument.Parse(made.Body).RootElement.GetProperty("id").GetGuid();
            await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
            await Recruitment.CareersSupport.ExecAsync(c, "update wf.workflow_instances set status = 'returned' where document_type = 'hrm.change_request' and document_id = $1", ct, change);
            await Recruitment.CareersSupport.ExecAsync(c, "update hrm.change_requests set current_snapshot = '{\"values\": null, \"returned\": {\"reason\": \"probe\"}}'::jsonb where id = $1", ct, change);
            var version = await Recruitment.CareersSupport.ScalarAsync<long>(c, "select row_version from hrm.change_requests where id = $1", ct, change);
            markers.Add(change.ToString());
            path = $"/api/hrm/me/change-requests/{change}";
            body = Json(new { proposed = new { kind = "current", address = new { line1 = "2 Probe Road", city = "Lahore" } }, rowVersion = version });
        }
        else if (CaseRoute(endpoint.Pattern))
        {
            // S1.72a: A's case type and a case of A owned by the token user (a declared member, so membership lets the positive control in), in the status the action needs.
            var made = await CaseSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (HelpdeskRoute(endpoint.Pattern))
        {
            // S1.72c: A's queue, category, tickets and articles, made through A's own API by the token user.
            var made = await HelpdeskSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (EngagementRoute(endpoint.Pattern))
        {
            // S1.72c instalment 2: A's announcement, poll and survey, made through A's own API by the token user.
            var made = await EngagementSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (AssetRoute(endpoint.Pattern))
        {
            // S1.72d: A's types, assets, issue, resource, booking and entitlement, made through A's own API by the token user.
            var made = await AssetSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (RecordRoute(endpoint.Pattern))
        {
            // S1.73a instalment 2: A's job (and, as the part grows, A's ID card, bulk update and restructure) made through A's API; the record routes are re-pointed at them.
            var made = await RecordSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (TrailRoute(endpoint.Pattern))
        {
            // S1.81b: A's trail rules, notice, assignment of another employee and, for the phone's command, a running session on the token user's phone (device-bound sessions in both customers).
            if (endpoint.Pattern == Trails + "/points")
            {
                tokenA = await PhoneTokenAsync(fx.CodeA, ct);
                tokenB = await PhoneTokenAsync(fx.CodeB, ct);
            }

            var made = await TrailSetupAsync(a, endpoint, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (ReviewFormRoute(endpoint.Pattern))
        {
            // G30: a person of A in probation whose policy names a published form of A.
            var made = await ReviewFormSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (TimesheetRoute(endpoint.Pattern))
        {
            // S1.90: timesheets switched on in both customers, A's project and a week of the token user's own employment in the state the route needs.
            var made = await TimesheetSetupAsync(a, endpoint, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (KioskPinRoute(endpoint.Pattern))
        {
            // G21: the PIN switched on in both customers for its own routes only, a number of the token user's own employment and a start code of another person of A.
            var made = await KioskPinSetupAsync(a, endpoint, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (TaskRoute(endpoint.Pattern))
        {
            // S1.67a: A's task type, template and task in the status the action needs (assigned to the token user's own employment), A's field-duty assignment.
            var made = await TaskSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (endpoint.Pattern.StartsWith("/api/hrm/me/internal-", StringComparison.Ordinal))
        {
            // S1.66d: A's internal posting (made by SQL in A's company, the careers settings on) and, for the withdrawal, an internal application of the token user's own employment.
            var made = await InternalJobSetupAsync(a, endpoint, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (endpoint.Pattern.StartsWith("/api/hrm/recruitment/", StringComparison.Ordinal))
        {
            // S1.66a: A's requisitions, postings, candidate and application (made by SQL in the status the action needs, in A's company); the record routes are re-pointed at them,
            // the lists and creates name A's company and requisition.
            var made = IsRecruitmentPartB(endpoint.Pattern) ? await RecruitmentPartBSetupAsync(a, endpoint, ct) : await RecruitmentSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body;
        }
        else if (ParallelRoutes.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            // S1.62a: A's parallel-run comparison (made by SQL in the status the action needs, with a legacy line and a difference where it works on one) over A's run, which is locked or
            // given a result as the route needs; the record routes are re-pointed at it, the other customer's calls name it.
            var made = await ParallelSetupAsync(a, endpoint, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body ?? body;
        }
        else if (BenefitRoutes.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            // S1.44a item 3: A's plan, enrolment and claim (made by SQL, so no worker or pay run is needed); the record routes are re-pointed at them and the create routes name them.
            var made = await BenefitSetupAsync(a, endpoint, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body ?? body;
        }
        else if (FundRoutes.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            // S1.44b: A's provident fund account (made by SQL, with a ledger entry unless the action closes it); the record routes are re-pointed at it, the other customer's calls name it.
            var made = await FundSetupAsync(a, endpoint, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body ?? body;
        }
        else if (endpoint.Pattern == "/api/hrm/liabilities/accrue")
        {
            // S1.44b: the accrual wants a locked regular run in the period: A's run of the probe is locked by SQL (the suite runs no worker); nobody is in its pay group, so the preview answers with nothing to accrue.
            await PayRunStageAsync(a, "locked", ct);
            body = Json(new { payPeriodId = a.PayRunPeriod, preview = true });
        }
        else if (endpoint.Pattern == "/api/hrm/pay-periods/{id:guid}/rates" && endpoint.Method == "POST")
        {
            // S1.75b: a rate is asked for in a currency the customer keeps; A gets one of its own for the probe.
            await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
            await using var insert = new NpgsqlCommand("""
                insert into ref.currencies select (jsonb_populate_record(null::ref.currencies, to_jsonb(x) || jsonb_build_object('id', $1, 'code', 'QZX'))).* from (select * from ref.currencies where is_active limit 1) x
                on conflict do nothing
                """, c);
            insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            await insert.ExecuteNonQueryAsync(ct);
        }
        else if (endpoint.Pattern.StartsWith("/api/hrm/comp/increment-", StringComparison.Ordinal) && endpoint.Pattern.Contains('{', StringComparison.Ordinal))
        {
            // S1.44a: A's increment cycle (made by the system user, so the token user may record an exception on it) and, where the action works on one, a proposal of the unlinked employment.
            var made = await IncrementSetupAsync(a, endpoint, ct);
            markers.AddRange(made.Markers);
            path = made.Path;
            body = made.Body ?? body;
        }
        else if (endpoint.Pattern == "/api/hrm/pay/retro/preview")
        {
            // S1.39a: a result of A's employee (no worker runs here, so A's run is not final: the positive control answers with no locked period); the other customer's
            // call names A's employee and must find nothing.
            await TraceRowAsync(a, ct);
        }
        else if (OffCycleEndpoints.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            // S1.39b: A's material for the off-cycle endpoint (a calculated or locked run with a result of A's employee, a hold, a reversal, a pending adjustment, a bonus
            // policy covering A's employees, an off-cycle run), made by SQL and A's own API calls; the other customer's calls name A's ids.
            var off = await OffCycleSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(off.Markers);
            path = off.Path;
            body = off.Body;
        }
        else if (SettlementEndpoints.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            // S1.43: A's leaver (an accepted separation in a period of A's pay group with no regular run) and, for the actions on a settlement, A's own settlement opened through
            // A's API and taken by SQL to the status the action needs; the other customer's calls name A's ids.
            var settlement = await SettlementSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(settlement.Markers);
            path = settlement.Path;
            body = settlement.Body;
        }
        else if (TaxEndpoints.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            // S1.36b: A's tax material made for the endpoint (a tax rule for the first employment, declarations, a calculated run, a table version, a result); the other
            // customer's calls name A's ids.
            var tax = await TaxSetupAsync(a, endpoint, tokenA, ct);
            markers.AddRange(tax.Markers);
            path = tax.Path;
            body = tax.Body;
        }
        else if (endpoint.Pattern == "/api/hrm/pay/whatif")
        {
            // S1.75a: A's run is calculated (by SQL: the suite runs no worker) with a result of A's employee; the simulation of A's run then answers for A only, and the other customer's call names A's run.
            await PayRunStageAsync(a, "calculated", ct);
            await TraceRowAsync(a, ct);
        }
        else if (endpoint.Pattern == "/api/hrm/pay/contributions/preview")
        {
            // S1.37b: A's run is calculated (by SQL: the suite runs no worker) and A has a TEST ONLY statutory table version to name; the preview of A's run then answers for A only.
            await PayRunStageAsync(a, "calculated", ct);
            var table = await ProbeTableAsync(a, ct);
            markers.Add(table.ToString());
            body = Json(new { runId = a.PayRun, versionIds = new[] { table } });
        }
        else if (StageStates.TryGetValue(endpoint.Method + " " + endpoint.Pattern, out var stage))
        {
            // S1.38a: A's run is put in the stage the action needs (the suite runs no worker, so nothing is calculated): validate a calculated run, review a
            // validated one, read a review document, resolve the flags of an employee row of the run; S1.38b: lock an approved run, reopen a locked one, close a paid one.
            await PayRunStageAsync(a, stage, ct);
        }

        if (PaymentStages.TryGetValue(endpoint.Method + " " + endpoint.Pattern, out var payment))
        {
            // S1.40a: A's run is finalized by SQL (the suite runs no worker) with a result and a payment instruction, its batches are made through the API, and the batch is taken as
            // far as the action needs (validated, downloaded, a failed line), so the positive control has a real batch or line to act on.
            var staged = await PaymentStageAsync(a, payment, endpoint.Pattern, ct);
            if (!endpoint.Pattern.Contains("payment-coverage", StringComparison.Ordinal))
            {
                path = staged.Path;
                body = staged.Body ?? body;
            }

            markers.AddRange(staged.Markers);
        }

        if (PayslipStages.TryGetValue(endpoint.Method + " " + endpoint.Pattern, out var payslip))
        {
            // S1.40b: A's run is finalized (as for the payment batches); a payslip is written for A's result when the action works on one, pointing at the bank file the staged batch stored, so the file
            // action has a real stored file to read (no worker runs in the suite, so no payslip is generated).
            var staged = await PayslipStageAsync(a, payslip == "slip", ct);
            if (staged.Slip is { } slip)
            {
                path = endpoint.Pattern.EndsWith("/file", StringComparison.Ordinal) ? $"/api/hrm/payslips/{slip}/file"
                    : endpoint.Pattern.EndsWith("/resend", StringComparison.Ordinal) ? $"/api/hrm/payslips/{slip}/resend" : $"/api/hrm/payslips/{slip}";
            }

            markers.AddRange(staged.Markers);
        }

        if (ReturnStages.TryGetValue(endpoint.Method + " " + endpoint.Pattern, out var returnStage))
        {
            // S1.46b: A's finalized run (through the payment stage), a return or a certificate row that points at the file of the staged bank file (no worker and no printing browser run in the suite) or, for the
            // actions that make one, A's TEST ONLY return or certificate template with its document layout; the other customer's calls name A's ids.
            var made = await ReturnStageAsync(a, returnStage, endpoint.Pattern, ct);
            markers.AddRange(made.Markers);
            path = made.Path ?? path;
            body = made.Body ?? body;
        }

        pushSecrets[a.PushDevice] = PushSecret;
        var before = await fx.FingerprintAsync(fx.CodeA, ct);

        foreach (var hints in new[] { false, true })
        {
            var label = hints ? "B host + B token + headers/query naming A" : "B host + B token";
            // S1.69d: the clone makes the caller's own saved view, whose name must differ at each call.
            var sent = endpoint.Pattern.EndsWith("/clone", StringComparison.Ordinal) ? Json(new { name = "probe view " + Guid.NewGuid().ToString("N")[..8], columns = CloneColumns }) : body;
            var reply = await SendAsync(fx.HostB, tokenB, method, path, sent, hints, ct);
            if ((int)reply.Status >= 500)
            {
                failures.Add($"{endpoint} [{label}]: server error {(int)reply.Status}. {Short(reply.Body)}");
            }
            else if (endpoint.Kind == EndpointKind.HrmRecordAction && reply.Status != HttpStatusCode.NotFound)
            {
                failures.Add($"{endpoint} [{label}]: expected 404 for A's record, got {(int)reply.Status}. {Short(reply.Body)}");
            }
            else if (endpoint.Kind == EndpointKind.HrmCatalog && reply.Status is not (HttpStatusCode.OK or HttpStatusCode.Created))
            {
                failures.Add($"{endpoint} [{label}]: B's own list was refused ({(int)reply.Status}); the path was not exercised. {Short(reply.Body)}");
            }

            var leaked = markers.Where(m => reply.Body.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
            if (leaked.Count > 0)
            {
                failures.Add($"{endpoint} [{label}]: LEAK: the response contains customer A's data {string.Join(", ", leaked)}. {Short(reply.Body)}");
            }
        }

        using var forger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (label, host, token, status) in new (string, string, string?, HttpStatusCode)[]
        {
            ("A host + B token", fx.HostA, tokenB, HttpStatusCode.Unauthorized),
            ("B host + A token", fx.HostB, tokenA, HttpStatusCode.Unauthorized),
            ("A host + no token", fx.HostA, null, HttpStatusCode.Unauthorized),
            ("A host + token signed by an untrusted key", fx.HostA, fx.Tenancy.Token(fx.CodeA, key: forger), HttpStatusCode.Unauthorized),
            ("unknown host + A token", "unknown-" + fx.Tenancy.Suffix + ".erp.test", tokenA, HttpStatusCode.NotFound),
        })
        {
            var reply = await SendAsync(host, token, method, path, body, hints: false, ct);
            if (reply.Status != status)
            {
                failures.Add($"{endpoint} [{label}]: expected {(int)status}, got {(int)reply.Status}. {Short(reply.Body)}");
            }
        }

        var changed = IsolationFixture.Changed(before, await fx.FingerprintAsync(fx.CodeA, ct));
        if (changed.Count > 0)
        {
            failures.Add($"{endpoint}: customer A's database changed during the cross-customer calls: {string.Join(", ", changed)}");
        }

        var first = RightAsked(endpoint) ? await SendAsync(fx.HostA, tokenA, method, path, body, hints: false, ct, endpoint.HrmPermission) : null; // S1.84c
        var own = await SendAsync(fx.HostA, tokenA, method, path, body, hints: false, ct);
        if (first is not null && RightMissing(endpoint, first, own, path + body, markers) is { } missing)
        {
            failures.Add(missing);
        }

        // S1.66b: the isolation fixture has no file store, so A's own resume reading answers with its domain refusal (409: no resume, nothing suggested to take over): the control still shows the route reaches A's own application.
        var domainRefusal = own.Status == HttpStatusCode.Conflict && endpoint.Pattern is "/api/hrm/recruitment/applications/{id:guid}/parse" or "/api/hrm/recruitment/applications/{id:guid}/parse/confirm" or "/api/hrm/recruitment/offers/{id:guid}/compensation" or "/api/hrm/checklist-tasks/{id:guid}/start-form";
        if (domainRefusal && first is not null && first.Status == own.Status)
        {
            failures.Add($"{endpoint} [the caller's right covers other records]: refused with the ordinary caller's own answer, which shows nothing. Ask {endpoint.HrmPermission} for the record first. {Short(first.Body)}"); // S1.94
        }

        if ((int)own.Status is < 200 or >= 300 && !domainRefusal)
        {
            failures.Add($"{endpoint}: positive control failed: A was not served on its own host ({(int)own.Status}). {Short(own.Body)}");
        }
        else if (endpoint.Pattern == "/api/hrm/duplicates" && !await QueueListsAsync(fx.HostA, tokenA, own.Body, a.Case, ct))
        {
            failures.Add($"{endpoint}: positive control failed: A's review queue does not list A's case {a.Case}.");
        }

        return failures;
    }

    /// <summary>The material each S1.40b action needs: a finalized run (<c>run</c>) or a payslip of it (<c>slip</c>).</summary>
    private static readonly Dictionary<string, string> PayslipStages = new(StringComparer.Ordinal)
    {
        ["POST /api/hrm/pay-runs/{id:guid}/payslips"] = "run",
        ["GET /api/hrm/payslips/{id:guid}"] = "slip",
        ["GET /api/hrm/payslips/{id:guid}/file"] = "slip",
        ["POST /api/hrm/payslips/{id:guid}/resend"] = "slip",
    };

    /// <summary>A's finalized run (through the payment stage) and, when asked, one payslip row of its result that points at the file of the staged bank file.</summary>
    private async Task<(Guid? Slip, List<string> Markers)> PayslipStageAsync(Material a, bool withSlip, CancellationToken ct)
    {
        var staged = await PaymentStageAsync(a, withSlip ? "downloaded" : "payable", "POST /api/hrm/payment-batches/{id}/status-import", ct);
        if (!withSlip)
        {
            return (null, staged.Markers);
        }

        var slip = Guid.CreateVersion7();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        await using var insert = new NpgsqlCommand("""
            insert into hrm.payslips (id, company_id, result_id, employment_id, pay_run_id, pay_period_id, version, language, file_id, file_checksum, generated_at, generated_by, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, r.company_id, r.id, r.employment_id, r.pay_run_id, r.pay_period_id, 1, 'en', b.file_id, 'probe', now(), $2, 'generated', now(), $2, now(), $2, 1
            from hrm.pay_results r join hrm.payment_batches b on b.pay_run_id = r.pay_run_id
            where r.pay_run_id = $3 and b.file_id is not null limit 1
            """, c);
        insert.Parameters.Add(new NpgsqlParameter { Value = slip });
        insert.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
        insert.Parameters.Add(new NpgsqlParameter { Value = a.PayRun });
        Assert.Equal(1, await insert.ExecuteNonQueryAsync(ct));
        var markers = new List<string>(staged.Markers) { slip.ToString() };
        return (slip, markers);
    }

    /// <summary>The material each S1.46b action needs: a return or certificate row of A's company, or the templates that make one.</summary>
    private static readonly Dictionary<string, string> ReturnStages = new(StringComparer.Ordinal)
    {
        ["GET /api/hrm/compliance/returns/{id:guid}"] = "return",
        ["GET /api/hrm/compliance/returns/{id:guid}/file"] = "return",
        ["POST /api/hrm/compliance/returns/generate"] = "return_templates",
        ["GET /api/hrm/tax-certificates/{id:guid}"] = "certificate",
        ["GET /api/hrm/tax-certificates/{id:guid}/file"] = "certificate",
        ["POST /api/hrm/tax-certificates/generate"] = "certificate_templates",
    };

    /// <summary>S1.46b: A's run is finalized through the payment stage; a stored return or certificate row points at the staged bank file, or TEST ONLY templates (no real authority, layout or statutory value) are added for the actions that make one.</summary>
    private async Task<(string? Path, string? Body, List<string> Markers)> ReturnStageAsync(Material a, string stage, string pattern, CancellationToken ct)
    {
        var staged = await PayslipStageAsync(a, withSlip: stage is "return" or "certificate", ct);
        var markers = new List<string>(staged.Markers);
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);

        async Task ExecAsync(string sql, params object[] values)
        {
            await using var cmd = new NpgsqlCommand(sql, c);
            foreach (var v in values)
            {
                cmd.Parameters.Add(new NpgsqlParameter { Value = v });
            }

            await cmd.ExecuteNonQueryAsync(ct);
        }

        async Task<(Guid Company, Guid Employment, int Year)> RunFactsAsync()
        {
            await using var read = new NpgsqlCommand("select r.company_id, e.employment_id, e.tax_year from hrm.pay_runs r join hrm.pay_results e on e.pay_run_id = r.id where r.id = $1 limit 1", c);
            read.Parameters.Add(new NpgsqlParameter { Value = a.PayRun });
            await using var reader = await read.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct), "A's run has a result");
            return (reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2));
        }

        var (company, employment, year) = await RunFactsAsync();
        if (stage is "return" or "certificate")
        {
            var row = Guid.CreateVersion7();
            var document = Guid.CreateVersion7();
            await ExecAsync("""
                insert into doc.generated_documents (id, company_id, template_version_id, owner_type, owner_id, file_id, is_password_protected, created_at, created_by)
                select $1, b.company_id, (select id from doc.template_versions limit 1), 'hrm.statutory_returns', $2, b.file_id, false, now(), $3 from hrm.payment_batches b where b.pay_run_id = $4 and b.file_id is not null limit 1
                """, document, row, BaselineSeed.SystemUserId, a.PayRun);
            await ExecAsync("""
                insert into hrm.statutory_returns (id, company_id, return_code, period_label, employment_id, generated_document_id, source_run_ids, kind, version_no, tax_year, provisional, file_id, row_count, figures, created_at, created_by)
                select $1, b.company_id, 'PROBE', 'PROBE', case when $5 = 'certificate' then $6::uuid else null end, $2, array[b.pay_run_id], $5, 1, case when $5 = 'certificate' then $7::int else null end, true, b.file_id, 1,
                       case when $5 = 'certificate' then '{"gross":"1.0000","taxDeducted":"0.0000"}'::jsonb else null end, now(), $3
                from hrm.payment_batches b where b.pay_run_id = $4 and b.file_id is not null limit 1
                """, row, document, BaselineSeed.SystemUserId, a.PayRun, stage, employment, year);
            markers.Add(row.ToString());
            var root = stage == "return" ? "/api/hrm/compliance/returns" : "/api/hrm/tax-certificates";
            return (pattern.EndsWith("/file", StringComparison.Ordinal) ? $"{root}/{row}/file" : $"{root}/{row}", null, markers);
        }

        var code = "PROBE" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var documentCode = "probe_doc_" + code.ToLowerInvariant();
        var kind = stage == "return_templates" ? "report" : "certificate";
        var format = stage == "return_templates" ? "csv" : "pdf";
        var body = stage == "return_templates" ? "employee_no\n{{ for l in lines }}{{ l.employee_no }}\n{{ end }}" : "<p>{{ employee.employee_no }}</p>";
        var template = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        await ExecAsync("""
            insert into doc.templates (id, code, name_i18n, kind, entity_type, company_id, language, source, active_version_id, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, '{"en":"TEST ONLY layout"}', $3, 'hrm.statutory_returns', $4, 'en', 'tenant', null, true, now(), $5, now(), $5, 1)
            """, template, documentCode, kind, company, BaselineSeed.SystemUserId);
        await ExecAsync("""
            insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 1, $3, $4, 'active', now(), $5, now(), $5, 1)
            """, version, template, body, format, BaselineSeed.SystemUserId);
        await ExecAsync("update doc.templates set active_version_id = $2 where id = $1", template, version);
        var statutory = Guid.CreateVersion7();
        await ExecAsync("""
            insert into hrm.statutory_return_templates (id, company_id, code, name_i18n, kind, authority, file_type, layout, field_sources, source, version_no, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, '{"en":"TEST ONLY template","ur":"صرف ٹیسٹ سانچہ"}', $4, 'TEST AUTHORITY', $5, jsonb_build_object('documentTemplate', $6::text), $7::jsonb, 'pack', 1, true, now(), $8, now(), $8, 1)
            """, statutory, company, code, stage == "return_templates" ? "return" : "certificate", format, documentCode,
            stage == "return_templates" ? "{\"source\":\"run_results\"}" : "{\"source\":\"tax_year_totals\"}", BaselineSeed.SystemUserId);
        markers.Add(statutory.ToString());
        return (null, stage == "return_templates"
            ? Json(new { templateId = statutory, payRunIds = new[] { a.PayRun }, periodLabel = "PROBE" })
            : Json(new { companyId = company, taxYear = year, templateId = statutory }), markers);
    }

    /// <summary>S1.37b: a TEST ONLY (fictional) statutory table version of the company of A's run, far in the future, for the contribution preview to name.</summary>
    private async Task<Guid> ProbeTableAsync(Material m, CancellationToken ct)
    {
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var id = Guid.CreateVersion7();
        await using var insert = new NpgsqlCommand("""
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            select $1, 'test.probe_' || right(replace($1::text, '-', ''), 24), company_id, 'tenant', 'rate', '{"en": "TEST ONLY fictional probe table"}'::jsonb, date '2091-01-01', now(), created_by, now(), created_by
            from hrm.pay_runs where id = $2
            """, c);
        insert.Parameters.Add(new NpgsqlParameter { Value = id });
        insert.Parameters.Add(new NpgsqlParameter { Value = m.PayRun });
        Assert.Equal(1, await insert.ExecuteNonQueryAsync(ct));
        return id;
    }

    /// <summary>The stage each S1.38a action needs A's run in for its positive control.</summary>
    private static readonly Dictionary<string, string> StageStates = new(StringComparer.Ordinal)
    {
        ["POST /api/hrm/pay-runs/{id:guid}/validate"] = "calculated",
        ["POST /api/hrm/pay-runs/{id:guid}/review"] = "validated",
        ["GET /api/hrm/pay-runs/{id:guid}/review"] = "reviewed",
        ["POST /api/hrm/pay-runs/{id:guid}/flags/resolve"] = "employee",
        ["POST /api/hrm/pay-runs/{id:guid}/lock"] = "approved", // S1.38b
        ["POST /api/hrm/pay-runs/{id:guid}/reopen"] = "locked",
        ["POST /api/hrm/pay-runs/{id:guid}/close"] = "paid",
    };

    /// <summary>How far A's payment material goes for each S1.40a action: the mode of the instruction and the stage of the batch the action needs.</summary>
    private static readonly Dictionary<string, string> PaymentStages = new(StringComparer.Ordinal)
    {
        ["POST /api/hrm/pay-runs/{id:guid}/payment-batches"] = "payable",
        ["GET /api/hrm/pay-runs/{id:guid}/payment-coverage"] = "payable",
        ["GET /api/hrm/payment-batches/{id:guid}/detail"] = "batch",
        ["POST /api/hrm/payment-batches/{id:guid}/validate"] = "batch",
        ["POST /api/hrm/payment-batches/{id:guid}/download"] = "batch",
        ["POST /api/hrm/payment-batches/{id:guid}/cancel"] = "batch",
        ["POST /api/hrm/payment-batches/{id:guid}/status-import"] = "downloaded",
        ["POST /api/hrm/payment-batches/{id:guid}/confirm"] = "downloaded",
        ["POST /api/hrm/payment-batches/{id:guid}/reissue"] = "failed",
        ["GET /api/hrm/payment-lines/{id:guid}/reveal"] = "batch",
        ["POST /api/hrm/payment-lines/{id:guid}/mark"] = "cheque",
    };

    private static readonly HashSet<string> FundRoutes =
    [
        "POST /api/hrm/pf/accounts/{id:guid}/close", "GET /api/hrm/pf/accounts/{id:guid}/statement", "GET /api/hrm/pf/accounts/{id:guid}/statement/file", "POST /api/hrm/pf/accounts/{id:guid}/entries",
    ];

    /// <summary>A's fund account of the unlinked employment (slice S1.44b): opened in 2019 (so TEST dates are never in the future), with a ledger entry unless the action closes it (a closed account holds nothing).</summary>
    private async Task<(string Path, string? Body, List<string> Markers)> FundSetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        var pattern = endpoint.Pattern;
        var account = Guid.CreateVersion7();
        var by = BaselineSeed.SystemUserId;
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        async Task Run(string sql, params object[] values)
        {
            await using var command = new NpgsqlCommand(sql, c);
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        }

        await Run("""
            insert into hrm.provident_fund_accounts (id, company_id, employment_id, scheme_code, opened_on, currency_code, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, $3, 'probe' || right($1::text, 8), date '2019-01-01', base_currency_code, 'active', now(), $4, now(), $4, 1 from org.companies where id = $2
            """, account, a.Org.Company, a.Unlinked, by);
        if (!pattern.EndsWith("/close", StringComparison.Ordinal))
        {
            await Run("""
                insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by)
                values ($1, $2, $3, date '2019-06-01', 'employee_contribution', 4242.4242, 'probe', $1, now(), $4)
                """, Guid.CreateVersion7(), a.Org.Company, account, by);
        }

        var markers = new List<string> { account.ToString() };
        var path = pattern.Replace("{id:guid}", account.ToString(), StringComparison.Ordinal);
        return (path, pattern.EndsWith("/entries", StringComparison.Ordinal) ? Json(new { kind = "adjustment", amount = 1m, date = "2020-01-02", reason = "Probe" }) : null, markers);
    }

    private static readonly string[] ProbeBaseKinds = ["test_profit"];

    /// <summary>The S1.54d endpoints (company funds, tax elections, taxpayer classes), whose material <see cref="CompanyFundSetupAsync"/> makes.</summary>
    private static readonly HashSet<string> CompanyFundRoutes = new(StringComparer.Ordinal)
    {
        "GET /api/hrm/company-funds", "GET /api/hrm/company-funds/payable", "GET /api/hrm/company-funds/{id:guid}", "GET /api/hrm/company-funds/{id:guid}/workers",
        "POST /api/hrm/company-funds", "PUT /api/hrm/company-funds/{id:guid}", "POST /api/hrm/company-funds/{id:guid}/approve", "POST /api/hrm/company-funds/{id:guid}/recalculate",
        "POST /api/hrm/company-funds/{id:guid}/return", "POST /api/hrm/company-funds/{id:guid}/lock", "POST /api/hrm/company-funds/{id:guid}/reverse", "POST /api/hrm/company-funds/{id:guid}/cancel",
        "GET /api/hrm/tax-election-queue", "GET /api/hrm/employments/{id:guid}/tax-elections", "POST /api/hrm/employments/{id:guid}/tax-elections",
        "POST /api/hrm/tax-elections/{id:guid}/decide", "POST /api/hrm/tax-elections/{id:guid}/withdraw",
        "GET /api/hrm/pay/tax/classes", "POST /api/hrm/pay/tax/classes/evaluate",
    };

    /// <summary>
    /// S1.54d: what each fund, election or class endpoint needs for its positive control. TEST ONLY, fictional values (codes <c>probe.*</c>, <c>test_*</c>); no statutory value (AS-4).
    /// </summary>
    private async Task<(string Path, string? Body, List<string> Markers)> CompanyFundSetupAsync(Material m, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var key = endpoint.Method + " " + endpoint.Pattern;
        var markers = new List<string>();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
        var year = today.Month >= 7 ? today.Year : today.Year - 1;
        var by = BaselineSeed.SystemUserId;
        var company = m.Org.Company;
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        async Task Exec(string sql, params object?[] values)
        {
            await using var command = new NpgsqlCommand(sql, c);
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
            }

            await command.ExecuteNonQueryAsync(ct);
        }

        async Task<Guid> FileAsync(string ownerType, Guid owner)
        {
            var file = Guid.CreateVersion7();
            await Exec("""
                insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, 'probe.pdf', 'application/pdf', 100, 'probe', 'probe/' || $1::text, 1, true, 'clean', now(), $5, now(), $5, 1)
                """, file, company, ownerType, owner, by);
            markers.Add(file.ToString());
            return file;
        }

        // A TEST company_fund policy of A's company (through A's API) with a TEST rate table, and a year of it entered by somebody else than the token user.
        async Task<(string Fund, Guid File)> FundPolicyAsync()
        {
            var fund = "probe_fund_" + Guid.NewGuid().ToString("N")[..8];
            var table = "probe.fund_" + Guid.NewGuid().ToString("N")[..12];
            var id = Guid.CreateVersion7();
            await Exec("""
                insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, 'tenant', 'rate', '{"en": "TEST ONLY fictional probe table"}'::jsonb, date '2091-01-01', now(), $1, now(), $1)
                """, id, table, company);
            await Exec("""
                insert into hrm.statutory_table_rows (id, table_id, seq, rate, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, 1, 0.05, '{}'::jsonb, now(), $2, now(), $2)
                """, Guid.CreateVersion7(), id);
            var policy = await PostAsync(fx.HostA, tokenA, "/api/hrm/policies", new
            {
                companyId = company, policyType = "company_fund", code = fund, name = new { en = "Probe TEST fund" },
                parameters = new { baseKinds = ProbeBaseKinds, tableDate = "period_end", rateTable = table, rounding = new { unit = 1, mode = "half_up" } },
            }, ct);
            var v1 = policy.GetProperty("versions")[0];
            await OkAsync(fx.HostA, tokenA, $"/api/hrm/policy-versions/{v1.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = "2020-01-01", rowVersion = v1.GetProperty("rowVersion").GetInt64() }, ct);
            markers.Add(policy.GetProperty("id").GetGuid().ToString());
            return (fund, await FileAsync("hrm.company_contributions", company));
        }

        async Task<Guid> YearAsync(string fund, Guid file, string status)
        {
            var id = Guid.CreateVersion7();
            await Exec("""
                insert into hrm.company_contributions (id, company_id, fund_code, period_start, period_end, base_kind, base_amount, currency_code, base_source, file_ids, entered_by, status,
                    created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, date '2091-07-01', date '2092-06-30', 'test_profit', 1000, 'PKR', 'probe', array[$4]::uuid[], $5, 'draft', now(), $5, now(), $5, 1)
                """, id, company, fund, file, Guid.CreateVersion7()); // entered by somebody else than the token user, who may then approve it (FR-XM-32)
            if (status is "approved" or "locked")
            {
                await Exec("update hrm.company_contributions set status = 'approved', approved_by = $2, approved_at = now(), rate = 0.05, liability = 50 where id = $1", id, Guid.CreateVersion7());
            }

            if (status == "locked")
            {
                await Exec("update hrm.company_contributions set status = 'locked', locked_by = $2, locked_at = now() where id = $1", id, Guid.CreateVersion7());
            }

            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> ElectionAsync()
        {
            var id = Guid.CreateVersion7();
            await Exec("""
                insert into hrm.tax_elections (id, company_id, employment_id, tax_year, kind, currency_code, file_ids, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, $2, $3, 'arrears_earlier_years', 'PKR', '{}'::uuid[], 'recorded', now(), $4, now(), $4, 1 from hrm.employments where id = $2
                """, id, m.Unlinked, year - 10 - Random.Shared.Next(80), Guid.CreateVersion7());
            markers.Add(id.ToString());
            return id;
        }

        object Base(string fund, Guid file) => new
        {
            companyId = company, fundCode = fund, periodStart = "2092-07-01", periodEnd = "2093-06-30", baseKind = "test_profit", baseAmount = 1000m, currencyCode = "PKR",
            baseSource = "probe", fileIds = new[] { file },
        };

        switch (key)
        {
            case "GET /api/hrm/company-funds":
            case "GET /api/hrm/company-funds/payable":
            {
                var (fund, file) = await FundPolicyAsync();
                await YearAsync(fund, file, "approved");
                return (endpoint.Pattern, null, markers);
            }

            case "POST /api/hrm/company-funds":
            {
                var (fund, file) = await FundPolicyAsync();
                return (endpoint.Pattern, Json(Base(fund, file)), markers);
            }

            case "GET /api/hrm/tax-election-queue":
                await ElectionAsync();
                return (endpoint.Pattern, null, markers);
            case "GET /api/hrm/employments/{id:guid}/tax-elections":
                await ElectionAsync();
                return ($"/api/hrm/employments/{m.Unlinked}/tax-elections", null, markers);
            case "POST /api/hrm/tax-elections/{id:guid}/decide":
                return ($"/api/hrm/tax-elections/{await ElectionAsync()}/decide", Json(new { decision = "reject", reason = "probe" }), markers);
            case "POST /api/hrm/tax-elections/{id:guid}/withdraw":
                return ($"/api/hrm/tax-elections/{await ElectionAsync()}/withdraw", null, markers);
            case "POST /api/hrm/employments/{id:guid}/tax-elections":
            {
                // A TEST tax rule offering the arrears election to the company's permanent employees (the unlinked employment is one), and a clean proof file of it.
                var rule = await PostAsync(fx.HostA, tokenA, "/api/hrm/policies", new
                {
                    companyId = company, policyType = "tax_rule", code = "TE" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe TEST tax rule with elections" },
                    parameters = new
                    {
                        taxYearStartMonth = 7, tableDate = "tax_year_start", slabTable = "probe.slab", @base = new { include = TaxableFlag }, projection = "remaining_months_equal",
                        credits = Array.Empty<object>(), surcharge = new { method = "none" }, minimumTax = new { method = "none" },
                        rounding = new { unit = 1, mode = "half_up" }, refundsInMonth = false, refundAtTrueUp = false,
                        irregularPayments = new { kinds = Array.Empty<object>(), arrearsOfEarlierYear = new { treatment = "in_month" } },
                        elections = new { arrearsOfEarlierYears = new { } },
                    },
                }, ct);
                var v1 = rule.GetProperty("versions")[0];
                var ruleFrom = await AccessScalarAsync<string>(c, """
                    select to_char(coalesce(max(p.end_date) + 1, date '2020-01-01'), 'YYYY-MM-DD') from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id
                    where r.company_id = $1 and r.status not in ('created', 'inputs_imported', 'cancelled')
                    """, ct, company);
                await OkAsync(fx.HostA, tokenA, $"/api/hrm/policy-versions/{v1.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = ruleFrom, rowVersion = v1.GetProperty("rowVersion").GetInt64() }, ct);
                var sets = await GetAsync(fx.HostA, tokenA, $"/api/hrm/policy-assignment-sets?companyId={company}&policyType=tax_rule", ct);
                DateOnly? latest = sets.GetProperty("latestFrom").ValueKind == JsonValueKind.String ? DateOnly.Parse(sets.GetProperty("latestFrom").GetString()!, System.Globalization.CultureInfo.InvariantCulture) : null;
                await OkAsync(fx.HostA, tokenA, "/api/hrm/policy-assignment-sets/activate", new
                {
                    companyId = company, policyType = "tax_rule", effectiveFrom = (latest ?? new DateOnly(2019, 12, 31)).AddDays(1), basedOn = latest,
                    assignments = new[] { new { policyId = rule.GetProperty("id").GetGuid(), precedence = 1, rule = new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } } } },
                }, ct);
                markers.Add(rule.GetProperty("id").GetGuid().ToString());
                var file = await FileAsync("hrm.tax_elections", m.Unlinked);
                return ($"/api/hrm/employments/{m.Unlinked}/tax-elections", Json(new { taxYear = year, kind = "arrears_earlier_years", fileIds = new[] { file }, years = new[] { new { taxYear = year - 1, taxableIncome = 100m } } }), markers);
            }

            case "GET /api/hrm/pay/tax/classes":
            {
                var record = Guid.CreateVersion7();
                await Exec("""
                    insert into hrm.taxpayer_class_records (id, company_id, employment_id, tax_year, class_code, basis, salary_income, other_income, currency_code, salary_share, threshold, comparison,
                        policy_version_id, created_at, created_by)
                    select $1, e.company_id, e.id, $3, 'test_salaried', 'manual', 1, 0, 'PKR', 1, 0.5, 'above', (select id from hrm.policy_versions limit 1), now(), $4
                    from hrm.employments e where e.id = $2
                    """, record, m.Unlinked, year, by);
                markers.Add(record.ToString());
                return (endpoint.Pattern, null, markers);
            }

            case "POST /api/hrm/pay/tax/classes/evaluate":
                return (endpoint.Pattern, Json(new { employmentId = m.Unlinked }), markers);
            default:
            {
                // The actions on a year: a draft (read, change, approve, cancel), an approved one (recalculate, send back, lock) or a locked one (reverse).
                var (fund, file) = await FundPolicyAsync();
                var status = key switch
                {
                    "POST /api/hrm/company-funds/{id:guid}/recalculate" or "POST /api/hrm/company-funds/{id:guid}/return" or "POST /api/hrm/company-funds/{id:guid}/lock" => "approved",
                    "POST /api/hrm/company-funds/{id:guid}/reverse" => "locked",
                    _ => "draft",
                };
                var year1 = await YearAsync(fund, file, status);
                var path = endpoint.Pattern.Replace("{id:guid}", year1.ToString(), StringComparison.Ordinal);
                var body = key switch
                {
                    "PUT /api/hrm/company-funds/{id:guid}" => Json(Base(fund, file)),
                    "POST /api/hrm/company-funds/{id:guid}/reverse" or "POST /api/hrm/company-funds/{id:guid}/cancel" or "POST /api/hrm/company-funds/{id:guid}/return" => Json(new { reason = "probe" }),
                    _ => null,
                };
                return (path, body, markers);
            }
        }
    }

    private static readonly HashSet<string> PrivacyRoutes =
    [
        "GET /api/hrm/privacy/categories", "POST /api/hrm/privacy/preview", "POST /api/hrm/privacy-requests", "POST /api/hrm/privacy-requests/{id:guid}/complete",
    ];

    /// <summary>A's privacy material (slice S1.53a): the person of the unlinked employment and, for completing, an approved erasure request of that person (SQL, made by somebody else than the token user).</summary>
    private async Task<(string Path, string? Body, List<string> Markers)> PrivacySetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        Guid person, company;
        await using (var read = new NpgsqlCommand("select person_id, company_id from hrm.employments where id = $1", c))
        {
            read.Parameters.Add(new NpgsqlParameter { Value = a.Unlinked });
            await using var r = await read.ExecuteReaderAsync(ct);
            Assert.True(await r.ReadAsync(ct));
            (person, company) = (r.GetGuid(0), r.GetGuid(1));
        }

        var markers = new List<string> { person.ToString() };
        switch (endpoint.Method + " " + endpoint.Pattern)
        {
            case "GET /api/hrm/privacy/categories":
                return ($"/api/hrm/privacy/categories?companyId={company}", null, markers);
            case "POST /api/hrm/privacy/preview":
                return ("/api/hrm/privacy/preview", Json(new { personId = person }), markers);
            case "POST /api/hrm/privacy-requests":
                return ("/api/hrm/privacy-requests", Json(new { kind = "access", personId = person, reason = "probe" }), markers);
            default:
                var id = Guid.CreateVersion7();
                await using (var insert = new NpgsqlCommand("""
                    insert into hrm.privacy_requests (id, company_id, request_no, kind, person_id, employment_id, received_on, reason, categories, plan, status,
                        created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, 'PRV-PROBE-' || substr($1::text, 1, 8), 'erasure', $3, $4, current_date, 'probe', '{}', jsonb_build_object('subjects', jsonb_build_array(jsonb_build_object('personId', $3, 'items', '[]'::jsonb))),
                        'approved', now(), $5, now(), $5, 1)
                    """, c))
                {
                    foreach (var v in new object[] { id, company, person, a.Unlinked, Guid.CreateVersion7() })
                    {
                        insert.Parameters.Add(new NpgsqlParameter { Value = v });
                    }

                    Assert.Equal(1, await insert.ExecuteNonQueryAsync(ct));
                }

                markers.Add(id.ToString());
                return ($"/api/hrm/privacy-requests/{id}/complete", Json(new { }), markers);
        }
    }

    private static readonly HashSet<string> ParallelRoutes =
    [
        "POST /api/hrm/parallel-runs", "GET /api/hrm/parallel-runs/{id:guid}", "PUT /api/hrm/parallel-runs/{id:guid}/tolerance", "POST /api/hrm/parallel-runs/{id:guid}/import",
        "POST /api/hrm/parallel-runs/{id:guid}/compare", "GET /api/hrm/parallel-runs/{id:guid}/differences", "POST /api/hrm/parallel-runs/{id:guid}/accept",
        "POST /api/hrm/parallel-runs/{id:guid}/assign", "GET /api/hrm/parallel-runs/{id:guid}/report", "POST /api/hrm/parallel-runs/{id:guid}/signoff-request",
        "POST /api/hrm/parallel-mappings/{id:guid}/end",
    ];

    /// <summary>
    /// A's parallel-run material (slice S1.62a; TEST ONLY amounts): a comparison of A's run in the status the action needs (draft for the tolerance and the import, imported with one legacy line
    /// for the comparison, compared with a difference for the review, the report and the sign-off request), a mapping to end, and, for the comparison, a result of A's employee in the run.
    /// </summary>
    private async Task<(string Path, string? Body, List<string> Markers)> ParallelSetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        var pattern = endpoint.Pattern;
        var by = BaselineSeed.SystemUserId;
        var markers = new List<string>();
        if (pattern == "/api/hrm/parallel-runs" && endpoint.Method == "POST")
        {
            await PayRunStageAsync(a, "locked", ct); // only a locked run is compared
            return ("/api/hrm/parallel-runs", Json(new { payRunId = a.PayRun, legacyLabel = "Probe " + Guid.NewGuid().ToString("N")[..6], toleranceAmount = 1m, tolerancePercent = 0.01m }), markers);
        }

        if (pattern.StartsWith("/api/hrm/parallel-mappings/", StringComparison.Ordinal))
        {
            var mapping = Guid.CreateVersion7();
            await using var mc = await fx.OpenAdminAsync(fx.CodeA, ct);
            await using var insert = new NpgsqlCommand("""
                insert into hrm.parallel_run_mappings (id, company_id, kind, legacy_code, component_id, is_net, valid_from, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 'component', 'PROBE' || right($1::text, 8), null, true, date '2020-01-01', now(), $3, now(), $3, 1)
                """, mc);
            insert.Parameters.Add(new NpgsqlParameter { Value = mapping });
            insert.Parameters.Add(new NpgsqlParameter { Value = a.Org.Company });
            insert.Parameters.Add(new NpgsqlParameter { Value = by });
            Assert.Equal(1, await insert.ExecuteNonQueryAsync(ct));
            markers.Add(mapping.ToString());
            return ($"/api/hrm/parallel-mappings/{mapping}/end", Json(new { validTo = "2031-01-01" }), markers);
        }

        var status = pattern.EndsWith("/compare", StringComparison.Ordinal) ? "imported"
            : pattern.EndsWith("/differences", StringComparison.Ordinal) || pattern.EndsWith("/accept", StringComparison.Ordinal) || pattern.EndsWith("/assign", StringComparison.Ordinal)
              || pattern.EndsWith("/report", StringComparison.Ordinal) || pattern.EndsWith("/signoff-request", StringComparison.Ordinal) ? "compared" : "draft";
        if (status == "imported")
        {
            await TraceRowAsync(a, ct); // a result of A's employee in A's run, so the comparison has our side to read
        }

        var run = Guid.CreateVersion7();
        var difference = Guid.CreateVersion7();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        async Task Run(string sql, params object[] values)
        {
            await using var command = new NpgsqlCommand(sql, c);
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        }

        await Run("""
            insert into hrm.parallel_runs (id, company_id, pay_run_id, currency_code, legacy_label, period_start, period_end, tolerance, tolerance_percent, version_no, compare_no, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, r.company_id, r.id, r.currency_code, 'Probe', pp.start_date, pp.end_date, 5, 0.01,
                   coalesce((select max(x.version_no) from hrm.parallel_runs x where x.pay_run_id = r.id), 0) + 1, 0, 'draft', now(), $2, now(), $2, 1
            from hrm.pay_runs r join hrm.pay_periods pp on pp.id = r.pay_period_id where r.id = $3
            """, run, by, a.PayRun);
        markers.Add(run.ToString());
        if (status != "draft")
        {
            await Run("""
                insert into hrm.parallel_run_lines (id, company_id, parallel_run_id, employment_id, legacy_employee_no, component_code, legacy_amount, row_no, currency_code, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, id, $3, 'PROBE-1', 'PROBE', 10, 2, currency_code, now(), $2, now(), $2, 1 from hrm.parallel_runs where id = $4
                """, Guid.CreateVersion7(), by, a.Unlinked, run);
            await Run("update hrm.parallel_runs set status = 'imported', imported_by = $2, imported_at = now(), row_count = 1 where id = $1", run, by);
        }

        if (status == "compared")
        {
            await Run("update hrm.parallel_runs set status = 'compared', compare_no = 1, compared_by = $2, compared_at = now(), summary = '{}'::jsonb where id = $1", run, by);
            await Run("""
                insert into hrm.parallel_run_differences (id, company_id, parallel_run_id, compare_no, employment_id, employee_key, component_code, legacy_amount, our_amount, difference, currency_code, class, hints, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, id, 1, $3, 'PROBE-1', 'PROBE', 10, 20, 10, currency_code, $5, '[]'::jsonb, now(), $2, now(), $2, 1 from hrm.parallel_runs where id = $4
                """, difference, by, a.Unlinked, run, pattern.EndsWith("/signoff-request", StringComparison.Ordinal) ? "within_tolerance" : "amount_difference"); // a sign-off waits for every unexplained difference (G23)
        }

        var root = $"/api/hrm/parallel-runs/{run}";
        return pattern switch
        {
            "/api/hrm/parallel-runs/{id:guid}/tolerance" => ($"{root}/tolerance", Json(new { amount = 2m, percent = 0.02m }), markers),
            "/api/hrm/parallel-runs/{id:guid}/import" => ($"{root}/import", Json(new { csv = "EmpNo,Code,Amount\nPROBE-1,PROBE,1\n", mapping = new { employeeKey = "EmpNo", componentCode = "Code", amount = "Amount" }, preview = true }), markers),
            "/api/hrm/parallel-runs/{id:guid}/accept" => ($"{root}/accept", Json(new { differenceIds = new[] { difference }, reason = "probe" }), markers),
            "/api/hrm/parallel-runs/{id:guid}/assign" => ($"{root}/assign", Json(new { differenceIds = new[] { difference }, comment = "probe" }), markers),
            "/api/hrm/parallel-runs/{id:guid}/compare" => ($"{root}/compare", null, markers),
            "/api/hrm/parallel-runs/{id:guid}/signoff-request" => ($"{root}/signoff-request", null, markers),
            _ => (pattern.Replace("{id:guid}", run.ToString(), StringComparison.Ordinal), null, markers),
        };
    }

    /// <summary>
    /// A's recruitment material (slice S1.66a): a requisition in the status the action needs (draft, or approved), a posting (draft or published) with a question, and a candidate with an
    /// application waiting for review, made by SQL in A's company as somebody else than the token user.
    /// </summary>
    /// <summary>
    /// A's internal postings material (slice S1.66d): a published internal posting of A's company, the careers settings on, a work address on the person of the token user's own employment, and
    /// for the withdrawal an internal application of that employment (a candidate row linked to it).
    /// </summary>
    private async Task<(string Path, string? Body, List<string> Markers)> InternalJobSetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        var key = endpoint.Method + " " + endpoint.Pattern;
        var company = a.Org.Company;
        var markers = new List<string>();
        var by = BaselineSeed.SystemUserId;
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        await Recruitment.CareersSupport.EnableAsync(c, ct);
        await Recruitment.CareersSupport.ExecAsync(c, "update org.org_units set is_active = true, is_deleted = false where id = $1 and (not is_active or is_deleted)", ct, a.Org.OrgUnit);
        var posting = await Recruitment.CareersSupport.PostingAsync(c, company, ct, "published", "Probe internal " + Guid.NewGuid().ToString("N")[..8]);
        await Recruitment.CareersSupport.ExecAsync(c, "update hrm.job_postings set internal_only = true where id = $1", ct, posting.Posting);
        markers.AddRange([posting.Requisition.ToString(), posting.Posting.ToString()]);
        var person = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select person_id from hrm.employments where id = $1", ct, a.Punching);
        var address = "internal-" + Guid.NewGuid().ToString("N")[..10] + "@probe.test";
        await Recruitment.CareersSupport.ExecAsync(c, """
            insert into hrm.person_contacts (id, person_id, kind, value, is_primary, created_at, created_by, updated_at, updated_by, row_version)
            values (gen_random_uuid(), $1, 'email_work', $2, true, now(), $3, now(), $3, 1)
            """, ct, person, address, by);
        switch (key)
        {
            case "GET /api/hrm/me/internal-jobs":
                return ("/api/hrm/me/internal-jobs", null, markers);
            case "GET /api/hrm/me/internal-jobs/{id:guid}":
                return ($"/api/hrm/me/internal-jobs/{posting.Posting}", null, markers);
            case "POST /api/hrm/me/internal-jobs/{id:guid}/apply":
                return ($"/api/hrm/me/internal-jobs/{posting.Posting}/apply", Json(new { noticeVersion = Recruitment.CareersSupport.NoticeVersion, consent = true, answers = new[] { new { questionId = posting.Question, value = true } } }), markers);
            case "GET /api/hrm/me/internal-applications":
                return ("/api/hrm/me/internal-applications", null, markers);
            case "POST /api/hrm/me/internal-applications/{id:guid}/withdraw":
            {
                var candidate = Guid.CreateVersion7();
                var application = Guid.CreateVersion7();
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.candidates (id, first_name, last_name, email, email_hash, source, employment_id, last_applied_at, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, 'Own', 'Probe', $2, $3, 'internal', $5, now(), now(), $4, now(), $4, 1)
                    """, ct, candidate, address, Guid.NewGuid().ToByteArray(), by, a.Punching);
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.applications (id, company_id, candidate_id, posting_id, requisition_id, org_unit_id, source, submitted_at, review_needed, knockout, status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, p.company_id, $2, p.id, p.requisition_id, p.org_unit_id, 'internal', now(), false, '[]'::jsonb, 'active', now(), $3, now(), $3, 1 from hrm.job_postings p where p.id = $4
                    """, ct, application, candidate, by, posting.Posting);
                markers.AddRange([candidate.ToString(), application.ToString()]);
                return ($"/api/hrm/me/internal-applications/{application}/withdraw", Json(new { }), markers);
            }

            default:
                throw new InvalidOperationException($"No probe target for internal postings endpoint {key}; extend HrmProbe.InternalJobSetupAsync.");
        }
    }

    private async Task<(string Path, string? Body, List<string> Markers)> RecruitmentSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var key = endpoint.Method + " " + endpoint.Pattern;
        var company = a.Org.Company;
        var root = "/api/hrm/recruitment";
        var markers = new List<string>();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var unit = a.Org.OrgUnit;
        await Recruitment.CareersSupport.ExecAsync(c, "update org.org_units set is_active = true, is_deleted = false where id = $1 and (not is_active or is_deleted)", ct, unit); // a requisition names an active unit
        async Task<Guid> DraftRequisitionAsync()
        {
            var id = Guid.CreateVersion7();
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into hrm.requisitions (id, company_id, requisition_no, org_unit_id, job_title, headcount, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, '', $3, 'Probe requisition', 1, 'draft', now(), $4, now(), $4, 1)
                """, ct, id, company, unit, BaselineSeed.SystemUserId);
            markers.Add(id.ToString());
            return id;
        }

        async Task<long> VersionAsync(string table, Guid id) => await Recruitment.CareersSupport.ScalarAsync<long>(c, $"select row_version from hrm.{table} where id = $1", ct, id);

        switch (key)
        {
            case "GET /api/hrm/recruitment/requisitions" or "GET /api/hrm/recruitment/postings" or "GET /api/hrm/recruitment/candidates" or "GET /api/hrm/recruitment/applications":
            {
                var listed = await Recruitment.CareersSupport.PostingAsync(c, company, ct);
                markers.AddRange([listed.Requisition.ToString(), listed.Posting.ToString()]);
                var candidate = await CandidateAsync(c, listed, markers, ct);
                markers.Add(candidate.ToString());
                return ($"{endpoint.Pattern}?companyId={company}", null, markers);
            }

            case "GET /api/hrm/recruitment/people": // G1 (R-3266)
                return ($"{root}/people?companyId={company}&search=an", null, markers);

            case "POST /api/hrm/recruitment/requisitions":
                return ($"{root}/requisitions", Json(new { companyId = company, orgUnitId = unit, jobTitle = "Probe hire", headcount = 1 }), markers);
            case "GET /api/hrm/recruitment/requisitions/{id:guid}" or "PUT /api/hrm/recruitment/requisitions/{id:guid}" or "GET /api/hrm/recruitment/requisitions/{id:guid}/check"
                or "POST /api/hrm/recruitment/requisitions/{id:guid}/cancel" or "POST /api/hrm/recruitment/requisitions/{id:guid}/submit":
            {
                var id = await DraftRequisitionAsync();
                var path = endpoint.Pattern.Replace("{id:guid}", id.ToString(), StringComparison.Ordinal);
                if (key.EndsWith("/submit", StringComparison.Ordinal))
                {
                    // A free place or none decides whether an exception reason is needed; A's own check answers it.
                    var check = await SendAsync(fx.HostA, tokenA, HttpMethod.Get, $"{root}/requisitions/{id}/check", null, hints: false, ct);
                    Assert.True(check.Status == HttpStatusCode.OK, check.Body);
                    var needed = JsonDocument.Parse(check.Body).RootElement.GetProperty("exceptionNeeded").GetBoolean();
                    return (path, Json(new { exceptionReason = needed ? "probe" : null, rowVersion = 1 }), markers);
                }

                return (path, key.StartsWith("PUT", StringComparison.Ordinal) ? Json(new { jobTitle = "Changed", rowVersion = 1 }) : Json(new { rowVersion = 1, reason = "probe" }), markers);
            }

            case "POST /api/hrm/recruitment/requisitions/{id:guid}/close":
            {
                var made = await Recruitment.CareersSupport.PostingAsync(c, company, ct, status: "draft");
                markers.AddRange([made.Requisition.ToString(), made.Posting.ToString()]);
                return ($"{root}/requisitions/{made.Requisition}/close", Json(new { rowVersion = await VersionAsync("requisitions", made.Requisition), reason = "probe" }), markers);
            }

            case "GET /api/hrm/recruitment/reports/{code}":
            {
                var made = await Recruitment.CareersSupport.PostingAsync(c, company, ct, status: "draft");
                markers.AddRange([made.Requisition.ToString(), made.Posting.ToString()]);
                return ($"{root}/reports/time_to_fill?companyId={company}", null, markers);
            }

            case "GET /api/hrm/recruitment/requisitions/{id:guid}/costs" or "POST /api/hrm/recruitment/requisitions/{id:guid}/costs" or "POST /api/hrm/recruitment/requisitions/{id:guid}/costs/{costId:guid}/remove":
            {
                var made = await Recruitment.CareersSupport.PostingAsync(c, company, ct, status: "draft"); // an approved, numbered requisition
                markers.AddRange([made.Requisition.ToString(), made.Posting.ToString()]);
                var currency = await Recruitment.CareersSupport.ScalarAsync<string>(c, "select base_currency_code::text from org.companies where id = $1", ct, company);
                var cost = Guid.CreateVersion7();
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.requisition_costs (id, requisition_id, kind, amount, currency_code, incurred_on, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, 'probe fee', 10, $3, current_date, now(), $4, now(), $4, 1)
                    """, ct, cost, made.Requisition, currency, BaselineSeed.SystemUserId);
                markers.Add(cost.ToString());
                return key switch
                {
                    "POST /api/hrm/recruitment/requisitions/{id:guid}/costs" => ($"{root}/requisitions/{made.Requisition}/costs", Json(new { kind = "probe agency", amount = "15.5", incurredOn = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }), markers),
                    "POST /api/hrm/recruitment/requisitions/{id:guid}/costs/{costId:guid}/remove" => ($"{root}/requisitions/{made.Requisition}/costs/{cost}/remove", Json(new { }), markers),
                    _ => ($"{root}/requisitions/{made.Requisition}/costs", null, markers),
                };
            }

            case "POST /api/hrm/recruitment/postings":
            {
                var made = await Recruitment.CareersSupport.PostingAsync(c, company, ct, status: "draft");
                markers.AddRange([made.Requisition.ToString(), made.Posting.ToString()]);
                return ($"{root}/postings", Json(new { requisitionId = made.Requisition, title = "Probe posting", description = "<p>Probe</p>" }), markers);
            }

            case "PUT /api/hrm/recruitment/postings/{id:guid}" or "PUT /api/hrm/recruitment/postings/{id:guid}/questions" or "POST /api/hrm/recruitment/postings/{id:guid}/publish":
            {
                var made = await Recruitment.CareersSupport.PostingAsync(c, company, ct, status: "draft");
                markers.AddRange([made.Requisition.ToString(), made.Posting.ToString()]);
                var version = await VersionAsync("job_postings", made.Posting);
                var path = endpoint.Pattern.Replace("{id:guid}", made.Posting.ToString(), StringComparison.Ordinal);
                return key switch
                {
                    "PUT /api/hrm/recruitment/postings/{id:guid}" => (path, Json(new { title = "Changed", rowVersion = version }), markers),
                    "PUT /api/hrm/recruitment/postings/{id:guid}/questions" => (path, Json(new { rowVersion = version, questions = new[] { new { kind = "text", required = false, text = new { en = "Why?", ur = "کیوں؟" } } } }), markers),
                    _ => (path, Json(new { rowVersion = version }), markers),
                };
            }

            case "GET /api/hrm/recruitment/postings/{id:guid}" or "POST /api/hrm/recruitment/postings/{id:guid}/unpublish" or "POST /api/hrm/recruitment/postings/{id:guid}/close":
            {
                var made = await Recruitment.CareersSupport.PostingAsync(c, company, ct);
                markers.AddRange([made.Requisition.ToString(), made.Posting.ToString()]);
                return (endpoint.Pattern.Replace("{id:guid}", made.Posting.ToString(), StringComparison.Ordinal), Json(new { rowVersion = await VersionAsync("job_postings", made.Posting) }), markers);
            }

            default:
            {
                var made = await Recruitment.CareersSupport.PostingAsync(c, company, ct);
                markers.AddRange([made.Requisition.ToString(), made.Posting.ToString()]);
                var candidate = await CandidateAsync(c, made, markers, ct);
                var application = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.applications where candidate_id = $1", ct, candidate);
                var path = endpoint.Pattern.Replace("{id:guid}", (key.Contains("/candidates/", StringComparison.Ordinal) ? candidate : application).ToString(), StringComparison.Ordinal);
                return (path, key.EndsWith("/review", StringComparison.Ordinal) ? Json(new { decision = "keep", reason = "probe", rowVersion = 1 }) : key.StartsWith("POST", StringComparison.Ordinal) ? Json(new { }) : null, markers);
            }
        }
    }

    private static bool SiteRoute(string pattern) =>
        pattern.StartsWith("/api/hrm/attendance/sites", StringComparison.Ordinal) || pattern.StartsWith("/api/hrm/attendance/fences", StringComparison.Ordinal)
        || pattern.StartsWith("/api/hrm/attendance/site-applicability", StringComparison.Ordinal) || pattern == "/api/hrm/employments/{id:guid}/attendance-sites";

    /// <summary>A site of A (S1.64a) on a location made for it, in the state the action needs, with its fence and applicability row; the target and body of the call.</summary>
    private async Task<(string Path, string? Body, List<string> Markers)> SiteSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var key = endpoint.Method + " " + endpoint.Pattern;
        var company = a.Org.Company;
        var root = "/api/hrm/attendance";
        var markers = new List<string>();
        var circle = new { shape = "circle", center = new { latitude = 24.86m, longitude = 67.01m }, radiusM = 120m };
        var rule = new { conditions = new[] { new { attribute = "unit", @operator = "equals", values = new[] { a.Org.OrgUnit } } } };
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);

        async Task<Guid> LocationAsync()
        {
            var id = Guid.CreateVersion7();
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, '{"en":"Probe site"}', $4, '{}', 'PB', 'Asia/Karachi', now(), $5, now(), $5)
                """, ct, id, company, "PS" + Guid.NewGuid().ToString("N")[..10], a.Org.Branch, BaselineSeed.SystemUserId);
            markers.Add(id.ToString());
            return id;
        }

        async Task<JsonElement> CallAsync(HttpMethod method, string path, object? body)
        {
            var reply = await SendAsync(fx.HostA, tokenA, method, path, body is null ? null : Json(body), hints: false, ct);
            Assert.True((int)reply.Status is >= 200 and < 300, path + ": " + reply.Body);
            return JsonDocument.Parse(reply.Body).RootElement.Clone();
        }

        async Task<Guid> SiteAsync(bool fence, string status = "draft")
        {
            var site = (await CallAsync(HttpMethod.Post, root + "/sites", new { companyId = company, locationId = await LocationAsync(), kind = "office" })).GetProperty("id").GetGuid();
            markers.Add(site.ToString());
            if (fence || status != "draft")
            {
                markers.Add((await CallAsync(HttpMethod.Post, $"{root}/sites/{site}/fences", circle)).GetProperty("fence").GetProperty("id").GetGuid().ToString());
            }

            if (status == "active")
            {
                await CallAsync(HttpMethod.Post, $"{root}/sites/{site}/activate", new { rowVersion = 1 });
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.attendance_sites set effective_from = date '2020-01-01' where id = $1", ct, site); // so it may end today
            }

            return site;
        }

        async Task<long> VersionAsync(string table, Guid id) => await Recruitment.CareersSupport.ScalarAsync<long>(c, $"select row_version from hrm.{table} where id = $1", ct, id);

        switch (key)
        {
            case "GET /api/hrm/attendance/sites":
                await SiteAsync(fence: true);
                return ($"{root}/sites?companyId={company}", null, markers);
            case "GET /api/hrm/attendance/sites/address-search":
                return ($"{root}/sites/address-search?q=probe", null, markers);
            case "POST /api/hrm/attendance/sites":
                return ($"{root}/sites", Json(new { companyId = company, locationId = await LocationAsync(), kind = "factory" }), markers);
            case "GET /api/hrm/attendance/sites/{id:guid}" or "PUT /api/hrm/attendance/sites/{id:guid}" or "POST /api/hrm/attendance/sites/{id:guid}/archive":
            {
                var site = await SiteAsync(fence: true);
                var path = endpoint.Pattern.Replace("{id:guid}", site.ToString(), StringComparison.Ordinal);
                return (path, key.StartsWith("GET", StringComparison.Ordinal) ? null : Json(new { kind = "warehouse", reason = "probe", rowVersion = await VersionAsync("attendance_sites", site) }), markers);
            }

            case "POST /api/hrm/attendance/sites/{id:guid}/activate":
            {
                var site = await SiteAsync(fence: true);
                return ($"{root}/sites/{site}/activate", Json(new { rowVersion = await VersionAsync("attendance_sites", site) }), markers);
            }

            case "POST /api/hrm/attendance/sites/{id:guid}/deactivate":
            {
                var site = await SiteAsync(fence: true, status: "active");
                return ($"{root}/sites/{site}/deactivate", Json(new { reason = "probe", rowVersion = await VersionAsync("attendance_sites", site) }), markers);
            }

            case "POST /api/hrm/attendance/sites/{id:guid}/fences":
                return ($"{root}/sites/{await SiteAsync(fence: false)}/fences", Json(circle), markers);
            case "POST /api/hrm/attendance/fences/{id:guid}/withdraw":
            {
                var site = await SiteAsync(fence: false);
                var fence = (await CallAsync(HttpMethod.Post, $"{root}/sites/{site}/fences", new { circle.shape, circle.center, circle.radiusM, validFrom = "2099-01-01" })).GetProperty("fence").GetProperty("id").GetGuid();
                markers.Add(fence.ToString());
                return ($"{root}/fences/{fence}/withdraw", Json(new { rowVersion = 1 }), markers);
            }

            case "POST /api/hrm/attendance/fences/check":
                await SiteAsync(fence: true);
                return ($"{root}/fences/check", Json(new { companyId = company, circle.shape, circle.center, circle.radiusM }), markers);
            case "POST /api/hrm/attendance/fences/read-file":
                return ($"{root}/fences/read-file", Json(new { companyId = company, text = """{"type":"Point","coordinates":[67.01,24.86],"radius":80}""" }), markers);
            case "POST /api/hrm/attendance/sites/{id:guid}/applicability":
                return ($"{root}/sites/{await SiteAsync(fence: true)}/applicability", Json(new { kind = "primary", rule, precedence = 10, validFrom = "2099-01-01" }), markers);
            case "POST /api/hrm/attendance/site-applicability/{id:guid}/end" or "POST /api/hrm/attendance/site-applicability/{id:guid}/remove":
            {
                var site = await SiteAsync(fence: true);
                var row = (await CallAsync(HttpMethod.Post, $"{root}/sites/{site}/applicability", new { kind = "secondary", rule, precedence = 20, validFrom = "2099-01-01" })).GetProperty("id").GetGuid();
                markers.Add(row.ToString());
                return (endpoint.Pattern.Replace("{id:guid}", row.ToString(), StringComparison.Ordinal), Json(new { validTo = "2099-06-01", rowVersion = 1 }), markers);
            }

            case "POST /api/hrm/attendance/site-applicability/preview":
                return ($"{root}/site-applicability/preview", Json(new { companyId = company, rule }), markers);
            case "GET /api/hrm/attendance/sites/{id:guid}/employees":
                return ($"{root}/sites/{await SiteAsync(fence: true, status: "active")}/employees", null, markers);
            default:
                await SiteAsync(fence: true, status: "active");
                return ($"/api/hrm/employments/{a.Employment}/attendance-sites", null, markers);
        }
    }

    private static readonly string[] ProbePunchKinds = ["in", "out"];

    private static bool LocationRoute(string pattern) =>
        pattern is "/api/hrm/attendance/mobile-punches" or "/api/hrm/attendance/my-locations" or "/api/hrm/attendance/my-location-exceptions" or "/api/hrm/attendance/location-indicators"
            or "/api/hrm/attendance/location-policy/simulate"
        || pattern.StartsWith("/api/hrm/attendance/location-notice", StringComparison.Ordinal) || pattern.StartsWith("/api/hrm/attendance/location-exceptions/", StringComparison.Ordinal)
        // S1.64c: the map, the executive summary, the evidence of one punch, the acceptable use and the purpose register.
        || pattern.StartsWith("/api/hrm/attendance/location-map", StringComparison.Ordinal) || pattern.StartsWith("/api/hrm/attendance/location-evidence/", StringComparison.Ordinal)
        || pattern.StartsWith("/api/hrm/attendance/location-use", StringComparison.Ordinal) || pattern.StartsWith("/api/hrm/attendance/location-purposes", StringComparison.Ordinal)
        || pattern.StartsWith("/api/hrm/attendance/journey", StringComparison.Ordinal) || pattern == "/api/hrm/attendance/my-journey" // S1.81a: field journeys and who has one
        || pattern == "/api/hrm/executive/map"; // S1.69c: the executive map over the S1.64c summary

    /// <summary>A registered phone and a device-bound session of the customer's token user (S1.61a), so a mobile command can be sent as that user.</summary>
    private async Task<string> PhoneTokenAsync(string code, CancellationToken ct)
    {
        var device = Guid.CreateVersion7();
        var session = Guid.CreateVersion7();
        var user = BaselineSeed.SystemUserId;
        await using var c = await fx.OpenAdminAsync(code, ct);
        await Recruitment.CareersSupport.ExecAsync(c, """
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.4.0', 'Probe phone', 'trusted', '{}'::jsonb, now(), now(), now(), $2, now(), $2)
            """, ct, device, user, "probe-" + Guid.NewGuid().ToString("N"));
        await Recruitment.CareersSupport.ExecAsync(c, """
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
            values ($1, $2, now(), now(), now() + interval '12 hours', $3, $4, now(), $2)
            """, ct, session, user, "probe-" + Guid.NewGuid().ToString("N"), device);
        return fx.Tenancy.SessionToken(code, user, session, device);
    }

    /// <summary>The target of a location route of S1.64b (A's notice, a returned review of the token user's own punch, A's company for HR's routes).</summary>
    private async Task<(string Path, string? Body, List<string> Markers)> LocationSetupAsync(Material a, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var root = "/api/hrm/attendance";
        var company = a.Org.Company;
        var markers = new List<string>();

        async Task<int> DraftAsync()
        {
            var reply = await SendAsync(fx.HostA, tokenA, HttpMethod.Post, root + "/location-notices",
                Json(new { companyId = company, texts = new[] { new { language = "en", title = "Probe notice", body = "Why the position is taken at a punch." } } }), hints: false, ct);
            Assert.True(reply.Status == HttpStatusCode.Created, reply.Body);
            var version = JsonDocument.Parse(reply.Body).RootElement.GetProperty("versionNo").GetInt32();
            await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
            markers.Add((await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.location_notices where company_id = $1 and version_no = $2 limit 1", ct, company, version)).ToString());
            return version;
        }

        string Journey(long? rowVersion) => Json(new
        {
            companyId = company, targetKind = "employees", employmentIds = new[] { a.Employment }, validFrom = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3), rowVersion,
        });

        async Task<Guid> JourneyAsync()
        {
            var id = Guid.CreateVersion7();
            await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into hrm.field_journeys (id, company_id, series_id, version_no, target_kind, people_count, note, valid_from, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $1, 1, 'employees', 1, 'probe', current_date - 1, now(), $3, now(), $3)
                """, ct, id, company, Guid.CreateVersion7());
            await Recruitment.CareersSupport.ExecAsync(c, "insert into hrm.field_journey_members (id, company_id, journey_id, employment_id, created_at, created_by) values ($1, $2, $3, $4, now(), $5)",
                ct, Guid.CreateVersion7(), company, id, a.Employment, BaselineSeed.SystemUserId);
            markers.Add(id.ToString());
            return id;
        }

        switch (endpoint.Method + " " + endpoint.Pattern)
        {
            case "POST /api/hrm/attendance/mobile-punches":
                return (root + "/mobile-punches", Json(new { direction = "in", locationStatus = "unavailable" }), markers);
            case "GET /api/hrm/attendance/location-notice":
                await DraftAsync();
                return (root + "/location-notice", null, markers);
            case "POST /api/hrm/attendance/location-notice/acknowledge":
            {
                var version = await DraftAsync();
                var published = await SendAsync(fx.HostA, tokenA, HttpMethod.Post, root + "/location-notices/publish", Json(new { companyId = company, versionNo = version }), hints: false, ct);
                Assert.True(published.Status == HttpStatusCode.OK, published.Body);
                return (root + "/location-notice/acknowledge", Json(new { companyId = company, versionNo = version, language = "en" }), markers);
            }

            case "GET /api/hrm/attendance/location-notices":
                await DraftAsync();
                return ($"{root}/location-notices?companyId={company}", null, markers);
            case "POST /api/hrm/attendance/location-notices":
                return (root + "/location-notices", Json(new { companyId = company, texts = new[] { new { language = "en", title = "Probe", body = "Probe text." } } }), markers);
            case "POST /api/hrm/attendance/location-notices/publish":
                return (root + "/location-notices/publish", Json(new { companyId = company, versionNo = await DraftAsync() }), markers);
            case "GET /api/hrm/attendance/location-indicators":
                return ($"{root}/location-indicators?companyId={company}", null, markers);
            case "POST /api/hrm/attendance/location-policy/simulate":
                return (root + "/location-policy/simulate", Json(new
                {
                    companyId = company, days = 7,
                    parameters = new
                    {
                        mode = "A", accuracyThresholdM = 50, defaultRadiusM = 100, toleranceM = 0, allowedEventTypes = ProbePunchKinds, offlineAllowed = false, photoRequired = false,
                        reasonMandatory = false, mockLocation = "flag", remoteWork = false, exceptionRoutes = Array.Empty<object>(), exceptionTypes = Array.Empty<object>(),
                    },
                }), markers);
            case "POST /api/hrm/attendance/location-exceptions/{id:guid}/resubmit":
            {
                // A returned review of the token user's own flagged punch (the token user's employment is the material's "Punching"), written as the engine leaves it.
                var exception = Guid.CreateVersion7();
                var instance = Guid.CreateVersion7();
                var user = BaselineSeed.SystemUserId;
                await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
                var employmentCompany = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Punching);
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.attendance_exceptions (id, company_id, employment_id, work_date, kind, status, event_id, event_date, severity, route, distance_m, reason, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, current_date, 'outside_fence', 'open', $4, current_date, 'low', 'hr', 120, 'probe', now(), $5, now(), $5, 1)
                    """, ct, exception, employmentCompany, a.Punching, Guid.CreateVersion7(), user);
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into wf.workflow_instances (id, company_id, version_id, document_type, document_id, requester_user_id, started_at, context, status, subject_user_ids, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, (select active_version_id from wf.workflow_definitions where code = 'hrm.location_exception'), 'hrm.location_exception', $3, $4, now(), '{}'::jsonb, 'returned', array[$4]::uuid[], now(), $4, now(), $4)
                    """, ct, instance, employmentCompany, exception, user);
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.attendance_exceptions set workflow_instance_id = $2 where id = $1", ct, exception, instance);
                markers.Add(exception.ToString());
                markers.Add(instance.ToString());
                return ($"{root}/location-exceptions/{exception}/resubmit", Json(new { reason = "Probe answer" }), markers);
            }

            case "POST /api/hrm/attendance/location-exceptions/{id:guid}/decide":
            {
                // Review S1.64b M1: an open location exception of another employee of A (never the token user's own) whose review does not run (none started).
                var exception = Guid.CreateVersion7();
                await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
                var employmentCompany = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Employment);
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.attendance_exceptions (id, company_id, employment_id, work_date, kind, status, event_id, event_date, severity, route, distance_m, reason, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, current_date, 'outside_fence', 'open', $4, current_date, 'low', 'hr', 120, 'probe', now(), $5, now(), $5, 1)
                    """, ct, exception, employmentCompany, a.Employment, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
                markers.Add(exception.ToString());
                return ($"{root}/location-exceptions/{exception}/decide", Json(new { decision = "accept" }), markers);
            }

            // S1.64c: the map of A's company (site precision: no acceptable-use gate), the executive summary with A's switch on, one evidence row of A's punch (written by
            // SQL as the capture writes it, without a position, and the token user's acceptable-use acknowledgement), the acceptable use, and A's purpose register.
            case "GET /api/hrm/attendance/location-map":
                return ($"{root}/location-map?companyId={company}&precision=site", null, markers);
            case "GET /api/hrm/attendance/location-map/summary":
            {
                // The switch on for the whole customer in both, so B's own call exercises the path too (with A's company id it finds nothing of A's).
                foreach (var (host, code) in new[] { (fx.HostA, fx.CodeA), (fx.HostB, fx.CodeB) })
                {
                    var on = await SendAsync(host, fx.Tenancy.Token(code), HttpMethod.Put, "/api/cfg/settings/hrm.att.map_executive_enabled",
                        Json(new { layer = "tenant", value = true, reason = "probe" }), hints: false, ct);
                    Assert.True(on.Status == HttpStatusCode.OK, on.Body);
                }

                return ($"{root}/location-map/summary?companyId={company}", null, markers);
            }

            case "GET /api/hrm/executive/map":
            {
                // S1.69c: the executive map is the S1.64c summary behind the executive workspace; the switch on in both customers, as for the summary itself.
                foreach (var (host, code) in new[] { (fx.HostA, fx.CodeA), (fx.HostB, fx.CodeB) })
                {
                    var on = await SendAsync(host, fx.Tenancy.Token(code), HttpMethod.Put, "/api/cfg/settings/hrm.att.map_executive_enabled",
                        Json(new { layer = "tenant", value = true, reason = "probe" }), hints: false, ct);
                    Assert.True(on.Status == HttpStatusCode.OK, on.Body);
                }

                return ($"/api/hrm/executive/map?companyId={company}", null, markers);
            }

            case "GET /api/hrm/attendance/location-evidence/{eventId:guid}":
            {
                var eventId = Guid.CreateVersion7();
                await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
                var employmentCompany = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select company_id from hrm.employments where id = $1", ct, a.Punching);
                var version = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.policy_versions where policy_id = $1 order by valid_from limit 1", ct, a.Policy);
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.location_evidence (id, company_id, event_id, event_date, employment_id, captured_at, received_at, location_status, result, mode, policy_version_id,
                        distance_m, network_status, risk_flags, reason, created_at, created_by)
                    values ($1, $2, $3, current_date, $4, now(), now(), 'unavailable', 'location_unavailable', 'B', $5, null, 'online', '{}'::jsonb, 'probe reason', now(), $6)
                    """, ct, Guid.CreateVersion7(), employmentCompany, eventId, a.Punching, version, BaselineSeed.SystemUserId);
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.location_use_acknowledgements (id, user_id, text_version, language, acknowledged_at, created_at, created_by)
                    values ($1, $2, 1, 'en', now(), now(), $2) on conflict (user_id, text_version) do nothing
                    """, ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
                markers.Add(eventId.ToString());
                return ($"{root}/location-evidence/{eventId}", null, markers);
            }

            case "GET /api/hrm/attendance/location-use":
                return (root + "/location-use", null, markers);
            case "POST /api/hrm/attendance/location-use/acknowledge":
                return (root + "/location-use/acknowledge", Json(new { version = 1, language = "en" }), markers);
            case "GET /api/hrm/attendance/location-purposes/register":
                return (root + "/location-purposes/register", null, markers);
            case "POST /api/hrm/attendance/location-purposes/suggested":
                return (root + "/location-purposes/suggested", null, markers);
            case "PUT /api/hrm/attendance/location-purposes/{id:guid}":
            {
                var added = await SendAsync(fx.HostA, tokenA, HttpMethod.Post, root + "/location-purposes/suggested", null, hints: false, ct);
                Assert.True((int)added.Status is >= 200 and < 300, added.Body);
                await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
                var purpose = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.location_purposes where code = 'punch_position'", ct);
                markers.Add(purpose.ToString());
                return ($"{root}/location-purposes/{purpose}", Json(new { purpose = "To check attendance at authorised workplaces (probe)", status = "to_review" }), markers);
            }

            // S1.81a: an assignment of an employee of A running since yesterday (written by SQL: the service starts one tomorrow at the earliest), A's lists, and the person's own day.
            case "GET /api/hrm/attendance/journey-assignments":
                await JourneyAsync();
                return ($"{root}/journey-assignments?companyId={company}", null, markers);
            case "POST /api/hrm/attendance/journey-assignments":
            case "POST /api/hrm/attendance/journey-assignments/preview":
                return (endpoint.Pattern, Journey(null), markers);
            case "POST /api/hrm/attendance/journey-assignments/{id:guid}/change":
                return ($"{root}/journey-assignments/{await JourneyAsync()}/change", Journey(1), markers);
            case "POST /api/hrm/attendance/journey-assignments/{id:guid}/end":
                return ($"{root}/journey-assignments/{await JourneyAsync()}/end", Json(new { validTo = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3), rowVersion = 1 }), markers);
            case "GET /api/hrm/attendance/journeys":
                return ($"{root}/journeys?employmentId={a.Employment}&precision=site", null, markers);
            case "GET /api/hrm/attendance/journeys/people":
                await JourneyAsync();
                return ($"{root}/journeys/people?companyId={company}", null, markers);

            case "GET /api/hrm/attendance/location-purposes/dpia":
                return ($"{root}/location-purposes/dpia?companyId={company}&language=en", null, markers);

            default:
                // GET my-locations, my-location-exceptions: the token user's own (none of A's ids in the path).
                return (endpoint.Pattern, null, markers);
        }
    }

    private static bool IsRecruitmentPartB(string pattern)
    {
        var tail = pattern["/api/hrm/recruitment/".Length..];
        return tail.StartsWith("pipelines", StringComparison.Ordinal) || tail.StartsWith("interviews", StringComparison.Ordinal) || tail.StartsWith("scorecard", StringComparison.Ordinal)
            || tail.StartsWith("my/scorecards", StringComparison.Ordinal) || tail.StartsWith("assessments", StringComparison.Ordinal) || tail.StartsWith("reference-checks", StringComparison.Ordinal)
            || tail.StartsWith("candidate-merges", StringComparison.Ordinal) || tail.Contains("/duplicates", StringComparison.Ordinal) || tail.EndsWith("/board", StringComparison.Ordinal)
            || tail.EndsWith("/compare", StringComparison.Ordinal) || tail.StartsWith("templates", StringComparison.Ordinal) || tail == "choices"
            || tail.StartsWith("offers", StringComparison.Ordinal) || tail.StartsWith("talent-", StringComparison.Ordinal) || tail.EndsWith("/erase", StringComparison.Ordinal)
            || (tail.StartsWith("applications/{id:guid}/", StringComparison.Ordinal) && !tail.EndsWith("/review", StringComparison.Ordinal));
    }

    /// <summary>
    /// A's recruitment part b material (slice S1.66b), made by SQL in A's company in the status the action needs: a default pipeline of two stages, a published posting with an application
    /// whose review is done, a scorecard template, and interviews of the probe's own employment (the one linked to the token user) with draft scorecards. Each call makes what it needs again.
    /// </summary>
    private async Task<(string Path, string? Body, List<string> Markers)> RecruitmentPartBSetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        var key = endpoint.Method + " " + endpoint.Pattern;
        var company = a.Org.Company;
        var root = "/api/hrm/recruitment";
        var markers = new List<string>();
        var by = BaselineSeed.SystemUserId;
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        await Recruitment.CareersSupport.ExecAsync(c, "update org.org_units set is_active = true, is_deleted = false where id = $1 and (not is_active or is_deleted)", ct, a.Org.OrgUnit);
        var interviewer = a.Punching; // the employment linked to the token user
        var currency = await Recruitment.CareersSupport.ScalarAsync<string>(c, "select base_currency_code::text from org.companies where id = $1", ct, company); // an offer line is in the company's own currency

        async Task<long> VersionAsync(string table, Guid id) => await Recruitment.CareersSupport.ScalarAsync<long>(c, $"select row_version from hrm.{table} where id = $1", ct, id);

        async Task<Guid> PipelineAsync(bool isDefault)
        {
            var id = Guid.CreateVersion7();
            if (isDefault)
            {
                var existing = await Recruitment.CareersSupport.ScalarAsync<Guid?>(c, "select id from hrm.pipelines where company_id = $1 and is_default and not is_deleted", ct, company);
                if (existing is { } found)
                {
                    markers.Add(found.ToString());
                    return found;
                }
            }

            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into hrm.pipelines (id, company_id, code, name_i18n, is_default, auto_reject_enabled, blind_scoring, is_active, is_deleted, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, '{"en":"Probe pipeline"}'::jsonb, $4, false, false, true, false, now(), $5, now(), $5, 1)
                """, ct, id, company, "pp" + Guid.NewGuid().ToString("N")[..10], isDefault, by);
            for (var i = 1; i <= 2; i++)
            {
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.pipeline_stages (id, pipeline_id, code, name_i18n, sort_order, notify_candidate, active, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, jsonb_build_object('en', $3::text), $4, false, true, now(), $5, now(), $5, 1)
                    """, ct, Guid.CreateVersion7(), id, "stage" + i.ToString(CultureInfo.InvariantCulture), i, by);
            }

            markers.Add(id.ToString());
            return id;
        }

        async Task<(Recruitment.CareersPosting Posting, Guid Application, Guid Candidate)> ApplicationAsync(string? title = null)
        {
            var posting = await Recruitment.CareersSupport.PostingAsync(c, company, ct, title: title ?? "Probe officer");
            var candidate = await CandidateAsync(c, posting, markers, ct);
            var application = await Recruitment.CareersSupport.ScalarAsync<Guid>(c, "select id from hrm.applications where candidate_id = $1", ct, candidate);
            await Recruitment.CareersSupport.ExecAsync(c, "update hrm.applications set review_needed = false where id = $1", ct, application);
            markers.AddRange([posting.Posting.ToString(), application.ToString()]);
            return (posting, application, candidate);
        }

        async Task<Guid> TemplateAsync()
        {
            var id = Guid.CreateVersion7();
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into hrm.scorecard_templates (id, company_id, code, name_i18n, competencies, scale_min, scale_max, is_active, is_deleted, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, '{"en":"Probe card"}'::jsonb, '[{"code":"skills","weight":3,"label":{"en":"Skills"}},{"code":"culture","weight":1,"label":{"en":"Culture"}}]'::jsonb, 1, 5, true, false, now(), $4, now(), $4, 1)
                """, ct, id, company, "pt" + Guid.NewGuid().ToString("N")[..10], by);
            markers.Add(id.ToString());
            return id;
        }

        async Task<(Guid Interview, Guid Card, Guid Application, Guid Template)> InterviewAsync(bool past, bool withCard)
        {
            var (_, application, _) = await ApplicationAsync();
            var template = await TemplateAsync();
            var interview = Guid.CreateVersion7();
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into hrm.interviews (id, application_id, round, starts_at, ends_at, mode, link, reschedule_count, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 1, $3, $4, 'virtual', 'https://meet.example.test/probe', 0, 'scheduled', now(), $5, now(), $5, 1)
                """, ct, interview, application, past ? DateTimeOffset.UtcNow.AddHours(-3) : DateTimeOffset.UtcNow.AddDays(10), past ? DateTimeOffset.UtcNow.AddHours(-2) : DateTimeOffset.UtcNow.AddDays(10).AddHours(1), by);
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into hrm.interview_panel (id, interview_id, interviewer_employment_id, response, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, 'pending', now(), $4, now(), $4, 1)
                """, ct, Guid.CreateVersion7(), interview, interviewer, by);
            var card = Guid.CreateVersion7();
            if (withCard)
            {
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.scorecards (id, application_id, interview_id, template_id, interviewer_employment_id, status, blind, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, $5, 'draft', false, now(), $6, now(), $6, 1)
                    """, ct, card, application, interview, template, interviewer, by);
            }

            markers.AddRange([interview.ToString(), card.ToString(), template.ToString()]);
            return (interview, card, application, template);
        }

        string Fill(Guid id) => endpoint.Pattern.Replace("{id:guid}", id.ToString(), StringComparison.Ordinal);
        const string Reason = "probe";

        switch (key)
        {
            case "GET /api/hrm/recruitment/pipelines":
                await PipelineAsync(isDefault: true);
                return ($"{root}/pipelines?companyId={company}", null, markers);
            case "GET /api/hrm/recruitment/pipelines/{id:guid}":
                return (Fill(await PipelineAsync(isDefault: true)), null, markers);
            case "POST /api/hrm/recruitment/pipelines":
                return ($"{root}/pipelines", Json(new { companyId = company, code = "np" + Guid.NewGuid().ToString("N")[..10], name = new { en = "New pipeline" }, stages = new[] { new { code = "only", name = new { en = "Only" } } } }), markers);
            case "PUT /api/hrm/recruitment/pipelines/{id:guid}":
            {
                var id = await PipelineAsync(isDefault: true);
                return (Fill(id), Json(new { name = new { en = "Renamed" }, rowVersion = await VersionAsync("pipelines", id) }), markers);
            }

            case "POST /api/hrm/recruitment/pipelines/{id:guid}/archive":
            {
                var id = await PipelineAsync(isDefault: false);
                return (Fill(id), Json(new { rowVersion = await VersionAsync("pipelines", id) }), markers);
            }

            // The texts and choices of G15 belong to the whole customer (option lists): a template made here must never be seen with the other customer's session.
            case "GET /api/hrm/recruitment/choices" or "GET /api/hrm/recruitment/templates" or "PUT /api/hrm/recruitment/templates/{id:guid}":
            {
                var item = Guid.CreateVersion7();
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into cfg.option_list_items (id, list_id, code, label_i18n, attributes, is_active, seq, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, l.id, $2, '{"en":"Probe template"}'::jsonb, '{"termsEn":"Dear {candidate_name}","termsUr":""}'::jsonb, true, 99, now(), $3, now(), $3, 1 from cfg.option_lists l where l.code = 'hrm.offer_templates'
                    """, ct, item, "probe_" + item.ToString("N")[..12], by);
                List<string> own = ["probe_" + item.ToString("N")[..12]];
                return key.StartsWith("PUT", StringComparison.Ordinal)
                    ? (Fill(item), Json(new { kind = "offer", name = new { en = "Probe changed" }, textEn = "Dear {candidate_name}", textUr = "", rowVersion = 1 }), own)
                    : ($"{root}/{(key.EndsWith("/choices", StringComparison.Ordinal) ? "choices" : "templates")}", null, own);
            }

            case "POST /api/hrm/recruitment/templates":
                return ($"{root}/templates", Json(new { kind = "offer", code = "np_" + Guid.NewGuid().ToString("N")[..10], name = new { en = "New template" }, textEn = "Dear {candidate_name}", textUr = "" }), markers);

            case "GET /api/hrm/recruitment/postings/{id:guid}/board" or "GET /api/hrm/recruitment/postings/{id:guid}/compare":
            {
                await PipelineAsync(isDefault: true);
                var made = await ApplicationAsync();
                return (Fill(made.Posting.Posting), null, markers);
            }

            case "POST /api/hrm/recruitment/applications/{id:guid}/move" or "POST /api/hrm/recruitment/applications/{id:guid}/reject" or "POST /api/hrm/recruitment/applications/{id:guid}/withdraw"
                or "POST /api/hrm/recruitment/applications/{id:guid}/reopen" or "GET /api/hrm/recruitment/applications/{id:guid}/history" or "POST /api/hrm/recruitment/applications/{id:guid}/parse"
                or "POST /api/hrm/recruitment/applications/{id:guid}/parse/confirm" or "GET /api/hrm/recruitment/applications/{id:guid}/pay-items":
            {
                await PipelineAsync(isDefault: true);
                var made = await ApplicationAsync();
                if (key.EndsWith("/reopen", StringComparison.Ordinal))
                {
                    await Recruitment.CareersSupport.ExecAsync(c, "update hrm.applications set status = 'rejected', reject_reason_code = 'not_a_fit', row_version = row_version + 1 where id = $1", ct, made.Application);
                }

                var version = await VersionAsync("applications", made.Application);
                object? body = key switch
                {
                    _ when key.EndsWith("/reject", StringComparison.Ordinal) => new { reasonCode = "not_a_fit", reason = Reason, rowVersion = version },
                    _ when key.EndsWith("/reopen", StringComparison.Ordinal) => new { reason = Reason, rowVersion = version },
                    _ when key.EndsWith("/withdraw", StringComparison.Ordinal) => new { reason = Reason, rowVersion = version },
                    _ when key.EndsWith("/move", StringComparison.Ordinal) => new { rowVersion = version },
                    _ when key.EndsWith("/confirm", StringComparison.Ordinal) => new { fields = new[] { "skills" }, rowVersion = version },
                    _ => null,
                };
                return (Fill(made.Application), body is null ? null : Json(body), markers);
            }

            case "GET /api/hrm/recruitment/candidates/{id:guid}/duplicates":
            {
                var made = await ApplicationAsync();
                return (Fill(made.Candidate), null, markers);
            }

            case "GET /api/hrm/recruitment/candidate-merges/preview" or "POST /api/hrm/recruitment/candidate-merges":
            {
                var source = await ApplicationAsync();
                var target = await ApplicationAsync();
                return key.StartsWith("GET", StringComparison.Ordinal)
                    ? ($"{root}/candidate-merges/preview?sourceId={source.Candidate}&targetId={target.Candidate}", null, markers)
                    : ($"{root}/candidate-merges", Json(new { sourceId = source.Candidate, targetId = target.Candidate, reason = Reason }), markers);
            }

            case "GET /api/hrm/recruitment/interviews":
                await InterviewAsync(past: false, withCard: true);
                return ($"{root}/interviews", null, markers);
            case "GET /api/hrm/recruitment/interviews/{id:guid}" or "GET /api/hrm/recruitment/interviews/{id:guid}/calendar" or "POST /api/hrm/recruitment/interviews/{id:guid}/respond":
            {
                var made = await InterviewAsync(past: false, withCard: true);
                return (Fill(made.Interview), key.StartsWith("POST", StringComparison.Ordinal) ? Json(new { response = "accepted" }) : null, markers);
            }

            case "POST /api/hrm/recruitment/interviews/{id:guid}/reschedule" or "POST /api/hrm/recruitment/interviews/{id:guid}/cancel" or "POST /api/hrm/recruitment/interviews/{id:guid}/complete":
            {
                var made = await InterviewAsync(past: key.EndsWith("/complete", StringComparison.Ordinal), withCard: false);
                var version = await VersionAsync("interviews", made.Interview);
                var later = DateTimeOffset.UtcNow.AddDays(20);
                return (Fill(made.Interview), Json(key.EndsWith("/reschedule", StringComparison.Ordinal)
                    ? new { startsAt = later, endsAt = later.AddHours(1), mode = "virtual", link = "https://meet.example.test/moved", reason = Reason, rowVersion = version }
                    : new { reason = Reason, rowVersion = version }), markers);
            }

            case "GET /api/hrm/recruitment/interviews/availability":
            {
                var made = await ApplicationAsync();
                var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(5).ToString("O", CultureInfo.InvariantCulture));
                var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(5).AddHours(2).ToString("O", CultureInfo.InvariantCulture));
                return ($"{root}/interviews/availability?applicationId={made.Application}&employments={interviewer}&from={from}&to={to}", null, markers);
            }

            case "POST /api/hrm/recruitment/applications/{id:guid}/interviews":
            {
                var made = await ApplicationAsync();
                var start = DateTimeOffset.UtcNow.AddDays(8);
                return (Fill(made.Application), Json(new { startsAt = start, endsAt = start.AddHours(1), mode = "virtual", link = "https://meet.example.test/new", panel = new[] { interviewer } }), markers);
            }

            case "GET /api/hrm/recruitment/scorecard-templates":
                await TemplateAsync();
                return ($"{root}/scorecard-templates?companyId={company}", null, markers);
            case "POST /api/hrm/recruitment/scorecard-templates":
                return ($"{root}/scorecard-templates", Json(new
                {
                    companyId = company, code = "nt" + Guid.NewGuid().ToString("N")[..10], name = new { en = "New card" }, scaleMin = 1, scaleMax = 5,
                    competencies = new[] { new { code = "a", weight = 1, label = new { en = "A" } } },
                }), markers);
            case "PUT /api/hrm/recruitment/scorecard-templates/{id:guid}":
            {
                var id = await TemplateAsync();
                return (Fill(id), Json(new { name = new { en = "Renamed card" }, rowVersion = await VersionAsync("scorecard_templates", id) }), markers);
            }

            case "GET /api/hrm/recruitment/my/scorecards":
                await InterviewAsync(past: false, withCard: true);
                return ($"{root}/my/scorecards", null, markers);
            case "GET /api/hrm/recruitment/scorecards/{id:guid}" or "PUT /api/hrm/recruitment/scorecards/{id:guid}" or "POST /api/hrm/recruitment/scorecards/{id:guid}/submit":
            {
                var made = await InterviewAsync(past: true, withCard: true);
                var version = await VersionAsync("scorecards", made.Card);
                return (Fill(made.Card), key switch
                {
                    "PUT /api/hrm/recruitment/scorecards/{id:guid}" => Json(new { comment = "Probe", rowVersion = version }),
                    "POST /api/hrm/recruitment/scorecards/{id:guid}/submit" => Json(new
                    {
                        ratings = new[] { new { competency = "skills", rating = 4m }, new { competency = "culture", rating = 3m } }, recommendation = "yes", comment = "Probe", rowVersion = version,
                    }),
                    _ => null,
                }, markers);
            }

            case "GET /api/hrm/recruitment/applications/{id:guid}/scorecards":
            {
                var made = await InterviewAsync(past: true, withCard: true);
                return (Fill(made.Application), null, markers);
            }

            case "GET /api/hrm/recruitment/applications/{id:guid}/assessments" or "POST /api/hrm/recruitment/applications/{id:guid}/assessments":
            {
                await PipelineAsync(isDefault: true);
                var made = await ApplicationAsync();
                return (Fill(made.Application), key.StartsWith("POST", StringComparison.Ordinal) ? Json(new { kind = "probe_kind", provider = "Probe lab", score = 5m, maxScore = 10m }) : null, markers);
            }

            case "POST /api/hrm/recruitment/assessments/push":
            {
                await PipelineAsync(isDefault: true);
                var made = await ApplicationAsync();
                return ($"{root}/assessments/push", Json(new { applicationId = made.Application, kind = "probe_kind", provider = "Probe connector", score = 5m, maxScore = 10m }), markers);
            }

            case "GET /api/hrm/recruitment/applications/{id:guid}/reference-checks" or "POST /api/hrm/recruitment/applications/{id:guid}/reference-consents" or "POST /api/hrm/recruitment/applications/{id:guid}/reference-checks":
            {
                var made = await ApplicationAsync();
                if (key.EndsWith("/reference-checks", StringComparison.Ordinal) && key.StartsWith("POST", StringComparison.Ordinal))
                {
                    await ConsentAsync(c, made.Candidate, made.Application, by, ct);
                }

                return (Fill(made.Application), key switch
                {
                    "POST /api/hrm/recruitment/applications/{id:guid}/reference-consents" => Json(new { action = "given", note = "Agreed by telephone, noted by the recruiter" }),
                    "POST /api/hrm/recruitment/applications/{id:guid}/reference-checks" => Json(new { kind = "reference", contact = new { name = "Probe Referee", relationship = "Manager" } }),
                    _ => null,
                }, markers);
            }

            case var k when k.Contains("/recruitment/offers", StringComparison.Ordinal):
            {
                await PipelineAsync(isDefault: true);
                var made = await ApplicationAsync();
                await Recruitment.CareersSupport.ExecAsync(c, "update hrm.applications set recruiter_user_id = null where id = $1", ct, made.Application);
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.pay_components (id, company_id, code, name_i18n, kind, payslip_order, source, created_at, created_by, updated_at, updated_by, row_version)
                    select gen_random_uuid(), $1, 'BASIC', '{"en":"Basic"}'::jsonb, 'earning', 1, 'tenant', now(), $2, now(), $2, 1
                    where not exists (select 1 from hrm.pay_components where company_id = $1 and code = 'BASIC' and not is_deleted)
                    """, ct, company, by);
                var offer = Guid.CreateVersion7();
                var stage = key switch
                {
                    _ when key.EndsWith("/submit", StringComparison.Ordinal) || key.StartsWith("PUT", StringComparison.Ordinal) => "draft",
                    _ when key.EndsWith("/send", StringComparison.Ordinal) => "approved",
                    _ when key.EndsWith("/countersign", StringComparison.Ordinal) => "accepted",
                    _ when key.EndsWith("/hire", StringComparison.Ordinal) || key.EndsWith("/compensation", StringComparison.Ordinal) => "countersigned",
                    _ => "sent",
                };
                if (key == "POST /api/hrm/recruitment/offers")
                {
                    return ($"{root}/offers", Json(new { applicationId = made.Application, jobTitle = "Probe officer", startDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30)), expiresAt = DateTimeOffset.UtcNow.AddDays(20), language = "en", lines = new[] { new { componentCode = "BASIC", amount = 1000m, currencyCode = currency } } }), markers);
                }

                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.offers (id, application_id, candidate_id, version, job_title, start_date, expires_at, language, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, 1, 'Probe officer', current_date + 30, now() + interval '30 days', 'en', 'draft', now(), $4, now(), $4, 1)
                    """, ct, offer, made.Application, made.Candidate, by);
                markers.Add(offer.ToString());
                var hasLines = stage == "draft";
                if (hasLines)
                {
                    await Recruitment.CareersSupport.ExecAsync(c, "insert into hrm.offer_lines (id, offer_id, component_code, amount, currency_code, created_at, created_by, updated_at, updated_by, row_version) values (gen_random_uuid(), $1, 'BASIC', 1000, $3, now(), $2, now(), $2, 1)", ct, offer, by, currency);
                }

                var order = new[] { "draft", "approved", "sent", "accepted", "countersigned" };
                var reached = Array.IndexOf(order, stage);
                if (reached >= 1)
                {
                    await Recruitment.CareersSupport.ExecAsync(c, "update hrm.offers set status = 'pending', submitted_at = now() where id = $1", ct, offer);
                    await Recruitment.CareersSupport.ExecAsync(c, "update hrm.offers set status = 'approved', decided_at = now() where id = $1", ct, offer);
                }

                if (reached >= 2)
                {
                    await Recruitment.CareersSupport.ExecAsync(c, "update hrm.offers set status = 'sent', sent_at = now(), terms_text = 'Probe terms', document_sha256 = repeat('a', 64), token_hash = decode(md5(random()::text), 'hex') where id = $1", ct, offer);
                }

                if (reached >= 3)
                {
                    await Recruitment.CareersSupport.ExecAsync(c, "update hrm.offers set status = 'accepted', responded_at = now(), evidence = '{}'::jsonb where id = $1", ct, offer);
                }

                if (reached >= 4)
                {
                    await Recruitment.CareersSupport.ExecAsync(c, "update hrm.offers set countersigned_by = $2, countersigned_at = now() where id = $1", ct, offer, by);
                }

                if (key.EndsWith("/countersign", StringComparison.Ordinal))
                {
                    // the probe's token user stands in for the system user: the offer was made by somebody else, so the countersignature is allowed (FR-XM-32)
                    await Recruitment.CareersSupport.ExecAsync(c, "update hrm.offers set created_by = gen_random_uuid() where id = $1", ct, offer);
                }

                var version = await VersionAsync("offers", offer);
                object? body = key switch
                {
                    "PUT /api/hrm/recruitment/offers/{id:guid}" => new
                    {
                        jobTitle = "Probe officer II", startDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30)), expiresAt = DateTimeOffset.UtcNow.AddDays(20), language = "en",
                        lines = new[] { new { componentCode = "BASIC", amount = 1000m, currencyCode = currency } }, rowVersion = version,
                    },
                    _ when key.EndsWith("/hire", StringComparison.Ordinal) && key.StartsWith("POST", StringComparison.Ordinal) => new
                    {
                        hire = new { person = new { firstName = "Hired" + Guid.NewGuid().ToString("N")[..8], gender = "unspecified" }, employeeType = "permanent", assignment = new { branchId = a.Org.Branch, title = "Probe officer" } }, // the unit is the requisition's (S1.66d L7)
                        rowVersion = version,
                    },
                    _ when key.EndsWith("/compensation", StringComparison.Ordinal) => new { rowVersion = version },
                    _ when key.StartsWith("POST", StringComparison.Ordinal) => new { rowVersion = version, reason = Reason },
                    _ => null,
                };
                if (key.EndsWith("/compensation", StringComparison.Ordinal))
                {
                    // the route needs the offer's own employment: use A's unlinked one (it has no pay yet and the offer has no lines, so the answer is the service's own refusal)
                    await Recruitment.CareersSupport.ExecAsync(c, "update hrm.offers set employment_id = $2, hired_at = now(), hired_by = $3 where id = $1", ct, offer, a.Unlinked, by);
                    body = new { rowVersion = await VersionAsync("offers", offer) };
                }

                return (Fill(offer), body is null ? null : Json(body), markers);
            }

            case "GET /api/hrm/recruitment/talent-pools" or "POST /api/hrm/recruitment/talent-pools" or "GET /api/hrm/recruitment/talent-search":
            {
                if (key.StartsWith("POST", StringComparison.Ordinal))
                {
                    return ($"{root}/talent-pools", Json(new { companyId = company, code = "tp" + Guid.NewGuid().ToString("N")[..10], name = "Probe pool" }), markers);
                }

                return (key.EndsWith("search", StringComparison.Ordinal) ? $"{root}/talent-search" : $"{root}/talent-pools", null, markers);
            }

            case "GET /api/hrm/recruitment/talent-pools/{id:guid}/members" or "POST /api/hrm/recruitment/talent-pools/{id:guid}/members" or "POST /api/hrm/recruitment/talent-pools/{id:guid}/members/{candidateId:guid}/remove":
            {
                await PipelineAsync(isDefault: true);
                var made = await ApplicationAsync();
                var pool = Guid.CreateVersion7();
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.talent_pools (id, company_id, code, name_i18n, is_active, is_deleted, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, '{"en":"Probe pool"}'::jsonb, true, false, now(), $4, now(), $4, 1)
                    """, ct, pool, company, "tp" + Guid.NewGuid().ToString("N")[..10], by);
                var consent = Guid.CreateVersion7();
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, given_at, expires_at, channel, created_at, created_by)
                    values ($1, $2, 'talent_pool', 'given', 'v1', now(), now() + interval '300 days', 'careers_page', now(), $3)
                    """, ct, consent, made.Candidate, by);
                markers.AddRange([pool.ToString(), consent.ToString()]);
                var path = Fill(pool).Replace("{candidateId:guid}", made.Candidate.ToString(), StringComparison.Ordinal);
                if (key.EndsWith("/remove", StringComparison.Ordinal))
                {
                    var member = Guid.CreateVersion7();
                    await Recruitment.CareersSupport.ExecAsync(c, """
                        insert into hrm.talent_pool_members (id, pool_id, candidate_id, consent_id, added_by, created_at, created_by, updated_at, updated_by, row_version)
                        values ($1, $2, $3, $4, $5, now(), $5, now(), $5, 1)
                        """, ct, member, pool, made.Candidate, consent, by);
                    markers.Add(member.ToString());
                    return (path, Json(new { reason = Reason, rowVersion = 1L }), markers);
                }

                return (path, key.StartsWith("POST", StringComparison.Ordinal) ? Json(new { candidateId = made.Candidate, note = "Probe" }) : null, markers);
            }

            case "POST /api/hrm/recruitment/candidates/{id:guid}/erase":
            {
                var made = await ApplicationAsync();
                return (Fill(made.Candidate), Json(new { reason = Reason }), markers);
            }

            default: // PUT /reference-checks/{id}, POST /reference-checks/{id}/contact/reveal
            {
                var made = await ApplicationAsync();
                var consent = await ConsentAsync(c, made.Candidate, made.Application, by, ct);
                var check = Guid.CreateVersion7();
                await Recruitment.CareersSupport.ExecAsync(c, """
                    insert into hrm.reference_checks (id, application_id, candidate_id, kind, consent_id, status, requested_at, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, 'reference', $4, 'requested', now(), now(), $5, now(), $5, 1)
                    """, ct, check, made.Application, made.Candidate, consent, by);
                markers.Add(check.ToString());
                return (Fill(check), endpoint.Method == "PUT" ? Json(new { status = "in_progress", rowVersion = 1 }) : null, markers);
            }
        }
    }

    private static async Task<Guid> ConsentAsync(NpgsqlConnection c, Guid candidate, Guid application, Guid by, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        await Recruitment.CareersSupport.ExecAsync(c, """
            insert into hrm.candidate_consents (id, candidate_id, kind, action, notice_version, application_id, given_at, channel, note, created_at, created_by)
            values ($1, $2, 'reference_check', 'given', 'v1', $3, now(), 'recruiter', 'Probe', now(), $4)
            """, ct, id, candidate, application, by);
        return id;
    }

    /// <summary>A candidate of A with an application to the posting that waits for a recruiter's review (made by SQL).</summary>
    private static async Task<Guid> CandidateAsync(NpgsqlConnection c, Recruitment.CareersPosting posting, List<string> markers, CancellationToken ct)
    {
        var candidate = Guid.CreateVersion7();
        var application = Guid.CreateVersion7();
        var name = "Cand" + Guid.NewGuid().ToString("N")[..10];
        await Recruitment.CareersSupport.ExecAsync(c, """
            insert into hrm.candidates (id, first_name, last_name, email, email_hash, source, last_applied_at, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'Probe', lower($2) || '@probe.test', $3, 'careers_page', now(), now(), $4, now(), $4, 1)
            """, ct, candidate, name, Guid.NewGuid().ToByteArray(), BaselineSeed.SystemUserId);
        await Recruitment.CareersSupport.ExecAsync(c, """
            insert into hrm.applications (id, company_id, candidate_id, posting_id, requisition_id, org_unit_id, source, submitted_at, review_needed, knockout, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, p.company_id, $2, p.id, p.requisition_id, p.org_unit_id, 'careers_page', now(), true, '[]'::jsonb, 'active', now(), $3, now(), $3, 1 from hrm.job_postings p where p.id = $4
            """, ct, application, candidate, BaselineSeed.SystemUserId, posting.Posting);
        markers.AddRange([candidate.ToString(), application.ToString(), name]);
        return candidate;
    }

    private static readonly HashSet<string> BenefitRoutes =
    [
        "PUT /api/hrm/comp/benefit-plans/{id:guid}", "POST /api/hrm/comp/benefit-enrollments", "POST /api/hrm/comp/benefit-enrollments/{id:guid}/change", "POST /api/hrm/comp/benefit-enrollments/{id:guid}/end",
        "POST /api/hrm/comp/benefit-claims", "POST /api/hrm/comp/benefit-claims/{id:guid}/decide", "POST /api/hrm/comp/benefit-claims/{id:guid}/paid", "POST /api/hrm/comp/benefit-claims/{id:guid}/payment",
    ];

    /// <summary>A's benefit material (slice S1.44a item 3): a plan, an enrolment of the unlinked employment and a claim in the status the action needs; made by SQL as somebody else than the token user.</summary>
    private async Task<(string Path, string? Body, List<string> Markers)> BenefitSetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        var pattern = endpoint.Pattern;
        var plan = Guid.CreateVersion7();
        var enrolment = Guid.CreateVersion7();
        var claim = Guid.CreateVersion7();
        var needsEnrolment = pattern.Contains("benefit-enrollments/", StringComparison.Ordinal) || pattern.Contains("benefit-claims", StringComparison.Ordinal);
        var claims = pattern.Contains("benefit-claims", StringComparison.Ordinal); // a claim is for a treatment that took place, so its enrolment began before today (R-3545)
        var needsClaim = claims && pattern.Contains("{id:guid}", StringComparison.Ordinal);
        var moved = pattern.EndsWith("/payment", StringComparison.Ordinal); // R-3539: a claim that waits for a salary
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        async Task Run(string sql, params object[] values)
        {
            await using var command = new NpgsqlCommand(sql, c);
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        }

        var by = BaselineSeed.SystemUserId;
        await Run("""
            insert into hrm.benefit_plans (id, company_id, code, name_i18n, kind, eligibility_rule, coverage, currency_code, claims_paid_via, claim_component_id, is_active, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, 'PROBE' || right($1::text, 8), '{"en": "Probe plan"}'::jsonb, 'medical', '{"conditions": []}'::jsonb, '{"dependentsAllowed": true}'::jsonb, base_currency_code,
                   case when $4 then 'payroll' else 'outside' end, case when $4 then $5::uuid end, true, now(), $3, now(), $3, 1
            from org.companies where id = $2
            """, plan, a.Org.Company, by, moved, a.OneTime);
        var markers = new List<string> { plan.ToString() };
        if (needsEnrolment)
        {
            await Run("""
                insert into hrm.benefit_enrollments (id, company_id, plan_id, employment_id, covered_relation_ids, valid_from, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, '{}', $6, now(), $5, now(), $5, 1)
                """, enrolment, a.Org.Company, plan, a.Unlinked, by, claims ? new DateOnly(2026, 1, 1) : new DateOnly(2031, 1, 1));
            markers.Add(enrolment.ToString());
        }

        if (needsClaim)
        {
            var sender = Guid.CreateVersion7(); // somebody else than the token user, or the decision is refused as the submitter's own (FR-XM-32)
            await Run("""
                insert into hrm.benefit_claims (id, company_id, enrollment_id, claim_date, amount_claimed, file_ids, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, date '2026-02-01', 100, '{}', 'submitted', now(), $4, now(), $4, 1)
                """, claim, a.Org.Company, enrolment, sender);
            if (moved)
            {
                await Run("""
                    insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, source_id, status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, o.id, $2, $3, $4, 100, o.base_currency_code, 'benefit_claim', $5, 'pending', now(), $6, now(), $6, 1 from org.companies o where o.id = $7
                    """, Guid.CreateVersion7(), a.Unlinked, a.Period, a.OneTime, claim, by, a.Org.Company);
            }

            if (!pattern.EndsWith("/decide", StringComparison.Ordinal))
            {
                await Run("""
                    update hrm.benefit_claims set status = 'approved', amount_approved = 100, decided_by = $2, decided_at = now(), paid_via = case when $3 then 'payroll' else 'outside' end,
                        payment_status = case when $3 then 'pending' else 'none' end, pay_input_id = (select i.id from hrm.pay_inputs i where i.source_id = $1), pay_period_id = (select i.pay_period_id from hrm.pay_inputs i where i.source_id = $1)
                    where id = $1
                    """, claim, by, moved);
            }

            markers.Add(claim.ToString());
        }

        return pattern switch
        {
            "/api/hrm/comp/benefit-plans/{id:guid}" => ($"/api/hrm/comp/benefit-plans/{plan}", null, markers),
            "/api/hrm/comp/benefit-enrollments" => ("/api/hrm/comp/benefit-enrollments", Json(new { planId = plan, employmentId = a.Unlinked, validFrom = "2031-01-01" }), markers),
            "/api/hrm/comp/benefit-claims" => ("/api/hrm/comp/benefit-claims", Json(new { enrollmentId = enrolment, claimDate = "2026-02-01", amountClaimed = 100m }), markers),
            _ => (pattern.Replace("{id:guid}", (needsClaim ? claim : enrolment).ToString(), StringComparison.Ordinal), null, markers),
        };
    }

    /// <summary>
    /// A's payment material (slice S1.40a): the run gets an employee row and a result (written as the engine writes them) and is then locked by SQL; the employment gets a payment
    /// instruction through the bank account service; a bank and a company bank account are inserted; the batches are made, and the batch is taken to the stage the action needs
    /// through the API. Returns the path and body of the action on the made batch or line.
    /// </summary>
    private async Task<(string Path, string? Body, List<string> Markers)> IncrementSetupAsync(Material a, ApiEndpoint endpoint, CancellationToken ct)
    {
        var pattern = endpoint.Pattern;
        var status = pattern.EndsWith("/apply", StringComparison.Ordinal) ? "approved" : pattern.Contains("/increment-proposals/", StringComparison.Ordinal) ? "open" : "draft";
        var proposalStatus = pattern.EndsWith("/apply", StringComparison.Ordinal) ? "approved" : pattern.EndsWith("/recommend", StringComparison.Ordinal) ? "proposed" : pattern.EndsWith("/review", StringComparison.Ordinal) ? "recommended" : null;
        var cycle = Guid.CreateVersion7();
        var proposal = Guid.CreateVersion7();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        await using (var insert = new NpgsqlCommand("""
            insert into hrm.increment_cycles (id, company_id, name, effective_date, currency_code, eligibility_rule, guidelines, basis_component_id, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, 'Probe cycle ' || right($1::text, 8), date '2031-01-01', base_currency_code, '{"conditions": []}'::jsonb, '{}'::jsonb, $3, $4, now(), $5, now(), $5, 1
            from org.companies where id = $2
            """, c))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = cycle });
            insert.Parameters.Add(new NpgsqlParameter { Value = a.Org.Company });
            insert.Parameters.Add(new NpgsqlParameter { Value = a.Component });
            insert.Parameters.Add(new NpgsqlParameter { Value = status });
            insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() }); // somebody else than the token user, so the exception is not refused as the maker's own
            Assert.Equal(1, await insert.ExecuteNonQueryAsync(ct));
        }

        var markers = new List<string> { cycle.ToString() };
        if (proposalStatus is not null)
        {
            await using var insert = new NpgsqlCommand("""
                insert into hrm.increment_proposals (id, company_id, cycle_id, employment_id, current_amount, proposed_amount, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, 100000, 100000, $5, now(), $6, now(), $6, 1)
                """, c);
            insert.Parameters.Add(new NpgsqlParameter { Value = proposal });
            insert.Parameters.Add(new NpgsqlParameter { Value = a.Org.Company });
            insert.Parameters.Add(new NpgsqlParameter { Value = cycle });
            insert.Parameters.Add(new NpgsqlParameter { Value = a.Unlinked });
            insert.Parameters.Add(new NpgsqlParameter { Value = proposalStatus });
            insert.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
            Assert.Equal(1, await insert.ExecuteNonQueryAsync(ct));
            markers.Add(proposal.ToString());
        }

        var path = pattern.Contains("/increment-proposals/", StringComparison.Ordinal)
            ? pattern.Replace("{id:guid}", proposal.ToString(), StringComparison.Ordinal)
            : pattern.Replace("{id:guid}", cycle.ToString(), StringComparison.Ordinal);
        return (path, null, markers);
    }

    private async Task<(string Path, string? Body, List<string> Markers)> PaymentStageAsync(Material a, string stage, string pattern, CancellationToken ct)
    {
        var token = fx.Tenancy.Token(fx.CodeA);
        var host = fx.HostA;
        var cheque = stage == "cheque";
        var company = Guid.Empty;
        var bank = Guid.CreateVersion7();
        var account = Guid.CreateVersion7();
        var template = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        var code = "PROBE" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        string currency;
        await PayRunStageAsync(a, "employee", ct); // an employee row of the run (calculated, its status copy cancelled)
        var result = await TraceRowAsync(a, ct);
        await PayRunStageAsync(a, "locked", ct);
        await using (var c = await fx.OpenAdminAsync(fx.CodeA, ct))
        {
            await using (var read = new NpgsqlCommand("select company_id, currency_code from hrm.pay_runs where id = $1", c))
            {
                read.Parameters.Add(new NpgsqlParameter { Value = a.PayRun });
                await using var reader = await read.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                company = reader.GetGuid(0);
                currency = reader.GetString(1).Trim();
            }

            foreach (var (sql, values) in new (string, object[])[]
            {
                ("insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Probe Bank\"}', 'PK', now(), $3, now(), $3)", [bank, code, BaselineSeed.SystemUserId]),
                ("insert into org.company_bank_accounts (id, company_id, bank_code, account_title, account_number, currency_code, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, $3, 'Probe account', '\\x00'::bytea, $4, now(), $5, now(), $5, 1)", [account, company, code, currency, BaselineSeed.SystemUserId]),
                ("insert into doc.templates (id, code, name_i18n, kind, entity_type, company_id, language, source, active_version_id, is_active, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, '{\"en\":\"Probe layout\"}', 'bank_file', 'hrm.payment_batches', null, 'en', 'tenant', null, true, now(), $3, now(), $3, 1)", [template, code.ToLowerInvariant(), BaselineSeed.SystemUserId]),
                ("insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, 1, 'reference,iban,amount' || chr(10) || '{{ for line in lines }}{{ line.reference }},{{ line.iban }},{{ line.amount }}' || chr(10) || '{{ end }}', 'csv', 'active', now(), $3, now(), $3, 1)", [version, template, BaselineSeed.SystemUserId]),
                ("update doc.templates set active_version_id = $2 where id = $1", [template, version]),
            })
            {
                await using var command = new NpgsqlCommand(sql, c);
                foreach (var value in values)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
            }
        }

        await using (var c = await fx.OpenAdminAsync(fx.CodeA, ct))
        {
            // The company's payment accounts change without a second person (the setting would hold the change for approval); written as a setting value, as the settings service leaves it.
            await using var setting = new NpgsqlCommand("""
                insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
                values (gen_random_uuid(), 'hrm.bank_accounts.requires_approval', 'company', $1, 'false'::jsonb, now(), $2, now(), $2)
                on conflict (setting_key, layer, scope_id) do update set value = 'false'::jsonb
                """, c);
            setting.Parameters.Add(new NpgsqlParameter { Value = company });
            setting.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
            Assert.Equal(1, await setting.ExecuteNonQueryAsync(ct));
        }

        string joined;
        await using (var c = await fx.OpenAdminAsync(fx.CodeA, ct))
        {
            await using var read = new NpgsqlCommand("select joining_date from hrm.employments where id = $1", c);
            read.Parameters.Add(new NpgsqlParameter { Value = a.LockedEmployment });
            joined = Iso((DateOnly)(await read.ExecuteScalarAsync(ct))!);
        }

        object change = cheque
            ? new { action = "add", paymentMode = "cheque", splitKind = "remainder", priority = 1, validFrom = joined }
            : new { action = "add", paymentMode = "bank_transfer", bankId = bank, accountTitle = "Probe salary account", iban = ProbeIban(), splitKind = "remainder", priority = 1, validFrom = joined };
        var added = await SendAsync(host, token, HttpMethod.Post, $"/api/hrm/employments/{a.LockedEmployment}/bank-accounts", Json(new { changes = new[] { change }, reason = "probe", duplicates = "review" }), hints: false, ct);
        Assert.True((int)added.Status is 200 or 201, added.Body);
        var markers = new List<string> { result.ToString() };
        if (stage == "payable")
        {
            return ($"/api/hrm/pay-runs/{a.PayRun}/payment-batches", Json(new { companyBankAccountId = account, templateId = template }), markers);
        }

        var made = await SendAsync(host, token, HttpMethod.Post, $"/api/hrm/pay-runs/{a.PayRun}/payment-batches", Json(new { companyBankAccountId = account, templateId = template }), hints: false, ct);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var batch = JsonDocument.Parse(made.Body).RootElement.GetProperty("items")[0].GetProperty("id").GetGuid();
        Guid line;
        string reference;
        await using (var c = await fx.OpenAdminAsync(fx.CodeA, ct))
        {
            await using var read = new NpgsqlCommand("select id, payment_reference from hrm.payment_lines where batch_id = $1", c);
            read.Parameters.Add(new NpgsqlParameter { Value = batch });
            await using var reader = await read.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            line = reader.GetGuid(0);
            reference = reader.GetString(1);
        }

        markers.AddRange([batch.ToString(), line.ToString(), reference]);
        var downloadedOn = default(DateOnly);
        if (stage is "downloaded" or "failed")
        {
            var downloaded = await SendAsync(host, token, HttpMethod.Post, $"/api/hrm/payment-batches/{batch}/download", null, hints: false, ct);
            Assert.True(downloaded.Status == HttpStatusCode.OK, downloaded.Body);
            downloadedOn = await MadeByAnotherAsync(batch, ct);
        }

        if (stage == "failed")
        {
            var failed = await SendAsync(host, token, HttpMethod.Post, $"/api/hrm/payment-batches/{batch}/status-import", Json(new { content = $"reference,status,reason\n{reference},failed,Account closed\n" }), hints: false, ct);
            Assert.True(failed.Status == HttpStatusCode.OK, failed.Body);
        }

        if (cheque)
        {
            var validated = await SendAsync(host, token, HttpMethod.Post, $"/api/hrm/payment-batches/{batch}/validate", null, hints: false, ct);
            Assert.True(validated.Status == HttpStatusCode.OK, validated.Body);
        }

        return stage switch
        {
            "downloaded" when pattern.EndsWith("/confirm", StringComparison.Ordinal) => ($"/api/hrm/payment-batches/{batch}/confirm", Json(new { valueDate = Iso(downloadedOn), reference = "Probe statement", reason = "probe" }), markers),
            "downloaded" => ($"/api/hrm/payment-batches/{batch}/status-import", Json(new { content = $"reference,status\n{reference},paid\n" }), markers),
            "failed" => ($"/api/hrm/payment-batches/{batch}/reissue", Json(new { sameAccountReason = "probe" }), markers),
            "cheque" => ($"/api/hrm/payment-lines/{line}/mark", Json(new { status = "issued", reference = "CHQ-1" }), markers),
            _ when pattern.EndsWith("/validate", StringComparison.Ordinal) => ($"/api/hrm/payment-batches/{batch}/validate", null, markers),
            _ when pattern.EndsWith("/download", StringComparison.Ordinal) => ($"/api/hrm/payment-batches/{batch}/download", null, markers),
            _ when pattern.EndsWith("/cancel", StringComparison.Ordinal) => ($"/api/hrm/payment-batches/{batch}/cancel", Json(new { reason = "probe" }), markers),
            _ when pattern.EndsWith("/reveal", StringComparison.Ordinal) => ($"/api/hrm/payment-lines/{line}/reveal", null, markers),
            _ => ($"/api/hrm/payment-batches/{batch}/detail", null, markers),
        };
    }

    /// <summary>G23: the batch as if somebody else had made it (whoever made a batch does not answer for its payments), and the day its file was downloaded, which is the value date.</summary>
    private async Task<DateOnly> MadeByAnotherAsync(Guid batch, CancellationToken ct)
    {
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        await using var command = new NpgsqlCommand("""
            update hrm.payment_batches set created_by = $2 where id = $1 returning (downloaded_at at time zone 'Asia/Karachi')::date
            """, c) { Parameters = { new() { Value = batch }, new() { Value = BaselineSeed.SystemUserId } } };
        return (DateOnly)(await command.ExecuteScalarAsync(ct))!;
    }

    private static string ProbeIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return $"PK{98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97):00}{bban}";
    }

    /// <summary>
    /// Puts A's run in a stage by SQL, as the engine and the stage service leave it (S1.38a): its status, a review entry in its stage log, or an employee row of
    /// the run (a calculated row without a result, its status copy cancelled so the exclusion constraint ignores it).
    /// </summary>
    private async Task PayRunStageAsync(Material m, string stage, CancellationToken ct)
    {
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        var sql = stage switch
        {
            "calculated" or "validated" => "update hrm.pay_runs set status = $2, total_gross = 0, total_net = 0, total_employer = 0, employee_count = 0 where id = $1",
            // S1.38b: approved with the fingerprint of its (no) results and the company live for payroll; locked; paid and posted (S1.40 and S1.45 report these), with
            // nothing left waiting in the period (the probe's input cancelled: close refuses a period with pending inputs).
            "approved" => """
                with live as (
                    insert into cfg.setup_tasks (id, module_id, task_key, company_id, is_required, completed_by, completed_at, status, created_at, created_by, updated_at, updated_by)
                    select gen_random_uuid(), 'hrm', 'go_live', company_id, false, created_by, now(), 'done', now(), created_by, now(), created_by from hrm.pay_runs where id = $1
                    on conflict do nothing returning 1)
                update hrm.pay_runs set status = $2, total_gross = 0, total_net = 0, total_employer = 0, employee_count = 0,
                    stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'approved', 'at', now(), 'by', created_by, 'resultsFingerprint', encode(sha256(''::bytea), 'hex')))
                where id = $1
                """,
            "locked" => "update hrm.pay_runs set status = $2, total_gross = 0, total_net = 0, total_employer = 0, employee_count = 0 where id = $1",
            "paid" => """
                with settled as (
                    update hrm.pay_inputs set status = 'cancelled' where status = 'pending' and pay_period_id = (select pay_period_id from hrm.pay_runs where id = $1) returning 1)
                update hrm.pay_runs set status = $2, total_gross = 0, total_net = 0, total_employer = 0, employee_count = 0,
                    stage_log = stage_log || '[{"stage":"locked"},{"stage":"paid"},{"stage":"posted"}]'::jsonb
                where id = $1
                """,
            "reviewed" => """
                update hrm.pay_runs set stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'in_review', 'at', now(), 'by', created_by, 'documentHash', 'probe',
                    'dualApproval', false, 'document', jsonb_build_object('format', 'pay-review-v1', 'runId', id))) where id = $1 and $2 <> ''
                """,
            _ => """
                insert into hrm.pay_run_employees (id, company_id, pay_run_id, employment_id, period_start, period_end, run_kind, run_status, snapshot, snapshot_hash, validation_flags,
                    status, created_at, created_by, updated_at, updated_by, row_version)
                select gen_random_uuid(), r.company_id, r.id, $3, p.start_date, p.end_date, r.kind, 'cancelled', '{}'::jsonb, '\x00'::bytea, array['missing_tax_id'], 'calculated',
                    now(), r.created_by, now(), r.created_by, 1
                from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.id = $1 and $2 <> ''
                """,
        };
        await using var command = new NpgsqlCommand(sql, c);
        command.Parameters.Add(new NpgsqlParameter { Value = m.PayRun });
        command.Parameters.Add(new NpgsqlParameter { Value = stage });
        if (stage == "employee")
        {
            command.Parameters.Add(new NpgsqlParameter { Value = m.LockedEmployment });
        }

        Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
    }

    /// <summary>The S1.43 settlement endpoints, whose material <see cref="SettlementSetupAsync"/> makes.</summary>
    private static readonly HashSet<string> SettlementEndpoints = new(StringComparer.Ordinal)
    {
        "GET /api/hrm/settlements", "POST /api/hrm/settlements", "GET /api/hrm/settlements/{id:guid}", "POST /api/hrm/settlements/{id:guid}/calculate", "POST /api/hrm/settlements/{id:guid}/lines",
        "POST /api/hrm/settlements/{id:guid}/lines/{lineId:guid}/remove", "POST /api/hrm/settlements/{id:guid}/assets", "POST /api/hrm/settlements/{id:guid}/items/{itemId:guid}/resolve",
        "POST /api/hrm/settlements/{id:guid}/submit", "POST /api/hrm/settlements/{id:guid}/cancel", "POST /api/hrm/settlements/{id:guid}/documents", "GET /api/hrm/me/settlement",
        "POST /api/hrm/me/settlement/{id:guid}/acknowledge", "GET /api/hrm/me/settlement/{id:guid}/documents/{letterId:guid}", "POST /api/hrm/separations/{id:guid}/end-sign-in", // G24
    };

    /// <summary>
    /// S1.43: what each settlement endpoint needs for its positive control. A new employment of A's pay group leaves (an accepted separation written by SQL) on a day of the free
    /// period (no regular run); A opens its settlement through the API (which makes the final-settlement run); the status an action needs (calculated with its run's result, approved)
    /// is written by SQL (the suite runs no worker). The acknowledgement works on a settlement of the probe's own employment, approved with the probe's issued letter.
    /// </summary>
    private async Task<(string Path, string? Body, List<string> Markers)> SettlementSetupAsync(Material m, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        async Task ExecAsync(string sql, params object?[] values)
        {
            await using var command = new NpgsqlCommand(sql, c);
            foreach (var v in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = v ?? DBNull.Value });
            }

            await command.ExecuteNonQueryAsync(ct);
        }

        var key = endpoint.Method + " " + endpoint.Pattern;
        if (key is "POST /api/hrm/me/settlement/{id:guid}/acknowledge" or "GET /api/hrm/me/settlement/{id:guid}/documents/{letterId:guid}")
        {
            var own = Guid.CreateVersion7();
            var settled = Guid.CreateVersion7();
            await ExecAsync("""
                insert into hrm.separations (id, company_id, employment_id, kind, submitted_on, notice_period_days, last_working_day, status, accepted_at, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, id, 'retirement', current_date, 0, current_date + 30, 'accepted', now(), now(), $3, now(), $3, 1 from hrm.employments where id = $2
                """, own, m.Punching, BaselineSeed.SystemUserId);
            await ExecAsync("""
                insert into hrm.final_settlements (id, company_id, employment_id, separation_id, clearance_status, open_items, currency_code, status, approved_at, statement_letter_id, final_letter_id,
                                                   last_working_day, separation_kind, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, id, $2, 'cleared', '{}'::jsonb, 'PKR', 'approved', now(), $3, $3, current_date + 30, 'retirement', now(), $4, now(), $4, 1 from hrm.employments where id = $5
                """, settled, own, m.LetterAck, BaselineSeed.SystemUserId, m.Punching);
            markers.Add(settled.ToString());
            return endpoint.Method == "GET" ? ($"/api/hrm/me/settlement/{settled}/documents/{m.LetterAck}", null, markers) : ($"/api/hrm/me/settlement/{settled}/acknowledge", Json(new { }), markers);
        }

        // A's leaver: hired in A's pay group, leaving on the sixth day of the free period.
        var hired = await PostAsync(fx.HostA, tokenA, "/api/hrm/employments", new
        {
            person = new { firstName = "Leaver" + Guid.NewGuid().ToString("N")[..8], gender = "unspecified" },
            companyId = m.Org.Company, employeeType = "permanent", joiningDate = "2024-01-01",
            assignment = new { orgUnitId = m.Org.OrgUnit, branchId = m.Org.Branch, title = "Probe leaver", payGroupId = m.PayGroup },
        }, ct);
        var leaver = hired.GetProperty("employment").GetProperty("id").GetGuid();
        var separation = Guid.CreateVersion7();
        await ExecAsync("""
            insert into hrm.separations (id, company_id, employment_id, kind, submitted_on, notice_period_days, last_working_day, status, accepted_at, created_at, created_by, updated_at, updated_by, row_version)
            select $1, e.company_id, e.id, 'retirement', p.start_date, 0, p.start_date + 5, 'accepted', now(), now(), $3, now(), $3, 1 from hrm.employments e, hrm.pay_periods p where e.id = $2 and p.id = $4
            """, separation, leaver, BaselineSeed.SystemUserId, m.FreePeriod);
        markers.Add(leaver.ToString());
        markers.Add(separation.ToString());
        if (key == "POST /api/hrm/separations/{id:guid}/end-sign-in")
        {
            // G24: A's leaver has the limited sign-in.
            var user = Guid.CreateVersion7();
            await ExecAsync("""
                insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, access_limit, access_valid_to, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $2 || '@probe.test', $2, 'en', 'Asia/Karachi', false, 'active', 'leaver', '2999-12-31', now(), $3, now(), $3)
                """, user, "left" + user.ToString("N")[20..], BaselineSeed.SystemUserId);
            await ExecAsync("update hrm.employments set user_ref = $1 where id = $2", user, leaver);
            await ExecAsync("update hrm.separations set status = 'completed', completed_at = now(), access_limited_at = now() where id = $1", separation);
            return ($"/api/hrm/separations/{separation}/end-sign-in", Json(new { }), markers);
        }

        if (key == "POST /api/hrm/settlements")
        {
            return ("/api/hrm/settlements", Json(new { separationId = separation }), markers);
        }

        var id = (await PostAsync(fx.HostA, tokenA, "/api/hrm/settlements", new { separationId = separation }, ct)).GetProperty("id").GetGuid();
        markers.Add(id.ToString());
        switch (key)
        {
            case "GET /api/hrm/settlements":
                return ("/api/hrm/settlements", null, markers);
            case "GET /api/hrm/settlements/{id:guid}":
                return ($"/api/hrm/settlements/{id}", null, markers);
            case "GET /api/hrm/me/settlement":
                return ("/api/hrm/me/settlement", null, markers);
            case "POST /api/hrm/settlements/{id:guid}/calculate":
                return ($"/api/hrm/settlements/{id}/calculate", Json(new { }), markers);
            case "POST /api/hrm/settlements/{id:guid}/lines":
                return ($"/api/hrm/settlements/{id}/lines", Json(new { kind = "other", componentId = m.OneTime, amount = 1m, note = "Probe line" }), markers);
            case "POST /api/hrm/settlements/{id:guid}/lines/{lineId:guid}/remove":
            {
                await PostAsync(fx.HostA, tokenA, $"/api/hrm/settlements/{id}/lines", new { kind = "other", componentId = m.OneTime, amount = 1m, note = "Probe line" }, ct);
                var line = (await GetAsync(fx.HostA, tokenA, $"/api/hrm/settlements/{id}", ct)).GetProperty("lines")[0].GetProperty("id").GetGuid();
                markers.Add(line.ToString());
                return ($"/api/hrm/settlements/{id}/lines/{line}/remove", Json(new { }), markers);
            }

            case "POST /api/hrm/settlements/{id:guid}/assets":
                return ($"/api/hrm/settlements/{id}/assets", Json(new { title = "Probe asset", amount = 1m }), markers);
            case "POST /api/hrm/settlements/{id:guid}/items/{itemId:guid}/resolve":
            {
                var item = (await PostAsync(fx.HostA, tokenA, $"/api/hrm/settlements/{id}/assets", new { title = "Probe asset", amount = 1m }, ct)).GetProperty("id").GetGuid();
                markers.Add(item.ToString());
                return ($"/api/hrm/settlements/{id}/items/{item}/resolve", Json(new { resolution = "recovered" }), markers);
            }

            case "POST /api/hrm/settlements/{id:guid}/submit":
                // Calculated with nothing open and no line, and its run calculated with a result of the leaver (the suite runs no worker).
                await ExecAsync("update hrm.final_settlements set status = 'calculated', calculated_at = now() where id = $1", id);
                await ExecAsync("update hrm.pay_runs set status = 'calculated' where id = (select pay_run_id from hrm.final_settlements where id = $1)", id);
                await ExecAsync("""
                    insert into hrm.pay_results (id, company_id, pay_run_id, employment_id, tax_year, pay_period_id, gross, deductions, net, employer_cost, taxable_income_ytd, tax_ytd,
                        worked_days, paid_days, created_at, created_by, updated_at, updated_by, row_version)
                    select gen_random_uuid(), r.company_id, r.id, $2, p.tax_year, p.id, 1, 0, 1, 0, 0, 0, 0, 0, now(), r.created_by, now(), r.created_by, 1
                    from hrm.final_settlements s join hrm.pay_runs r on r.id = s.pay_run_id join hrm.pay_periods p on p.id = r.pay_period_id where s.id = $1
                    """, id, leaver);
                // S1.43 review finding 2: the leaver's stored snapshot says what the run was given (here no settlement line, as the settlement has none).
                await ExecAsync("""
                    update hrm.pay_run_employees set status = 'calculated', snapshot = $3::jsonb
                    where pay_run_id = (select pay_run_id from hrm.final_settlements where id = $1) and employment_id = $2
                    """, id, leaver, Erp.Hrm.Application.Payroll.PaySnapshotCodec.Pack("{\"inputs\":[]}"u8.ToArray()).RootElement.GetRawText());
                return ($"/api/hrm/settlements/{id}/submit", Json(new { }), markers);
            case "POST /api/hrm/settlements/{id:guid}/cancel":
                return ($"/api/hrm/settlements/{id}/cancel", Json(new { reason = "Probe cancel" }), markers);
            case "POST /api/hrm/settlements/{id:guid}/documents":
                // An approved settlement has its net: the full-and-final letter states it (R-3301).
                await ExecAsync("update hrm.final_settlements set status = 'approved', clearance_status = 'cleared', approved_at = now(), net_amount = 1 where id = $1", id);
                return ($"/api/hrm/settlements/{id}/documents", Json(new { }), markers);
            default:
                throw new InvalidOperationException("no settlement material for " + key);
        }
    }

    /// <summary>The S1.39b off-cycle endpoints, whose material <see cref="OffCycleSetupAsync"/> makes.</summary>
    private static readonly HashSet<string> OffCycleEndpoints = new(StringComparer.Ordinal)
    {
        "POST /api/hrm/pay-runs/{id:guid}/holds", "POST /api/hrm/salary-holds/{id:guid}/release", "GET /api/hrm/salary-hold-views", "POST /api/hrm/pay-results/{id:guid}/reverse",
        "GET /api/hrm/pay-result-reversal-views", "POST /api/hrm/bonus-batches/preview", "POST /api/hrm/bonus-batches", "GET /api/hrm/bonus-batches", "GET /api/hrm/retro-adjustment-views",
        "POST /api/hrm/retro-adjustments/{id:guid}/defer", "POST /api/hrm/retro-adjustments/{id:guid}/cancel", "POST /api/hrm/pay-runs/{id:guid}/cancel",
        "GET /api/hrm/expense-payments/waiting", "GET /api/hrm/held-releases/waiting", // S1.62b
        "GET /api/hrm/pay-runs/{id:guid}/early-releases", // S1.82a
    };

    /// <summary>
    /// S1.39b: what each off-cycle endpoint needs for its positive control (TEST ONLY amounts). A's run of the probe is calculated or locked by SQL (the suite runs no worker) with a
    /// result of A's S1.31 employee; a hold, a reversal, a pending adjustment and a bonus input are rows of A's own; the bonus policy is made through A's API.
    /// </summary>
    private async Task<(string Path, string? Body, List<string> Markers)> OffCycleSetupAsync(Material m, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var markers = new List<string>();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        async Task ExecAsync(string sql, params object?[] values)
        {
            await using var command = new NpgsqlCommand(sql, c);
            foreach (var v in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = v ?? DBNull.Value });
            }

            await command.ExecuteNonQueryAsync(ct);
        }

        async Task<T> ScalarAsync<T>(string sql, params object?[] values)
        {
            await using var command = new NpgsqlCommand(sql, c);
            foreach (var v in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = v ?? DBNull.Value });
            }

            return (T)(await command.ExecuteScalarAsync(ct))!;
        }

        // A result of A's employee in A's run, then the run finalized (a result is written before the lock; the lock refuses one after it).
        async Task<Guid> LockedResultAsync()
        {
            var result = await TraceRowAsync(m, ct);
            await PayRunStageAsync(m, "locked", ct);
            markers.Add(result.ToString());
            return result;
        }

        async Task<Guid> AdjustmentAsync()
        {
            await LockedResultAsync();
            var id = Guid.CreateVersion7();
            await ExecAsync("""
                insert into hrm.retro_adjustments (id, company_id, employment_id, original_run_id, original_pay_period_id, cause_type, component_id, amount, currency_code, status,
                    created_at, created_by, updated_at, updated_by, row_version)
                select $1, r.company_id, $2, r.id, r.pay_period_id, 'probe', $3, 100, r.currency_code, 'pending', now(), r.created_by, now(), r.created_by, 1 from hrm.pay_runs r where r.id = $4
                """, id, m.LockedEmployment, m.OneTime, m.PayRun);
            markers.Add(id.ToString());
            return id;
        }

        async Task<Guid> HoldAsync()
        {
            var id = Guid.CreateVersion7();
            await ExecAsync("""
                insert into hrm.salary_holds (id, company_id, employment_id, reason, held_from_run_id, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, r.company_id, $2, 'probe hold', r.id, 'active', now(), $3, now(), $3, 1 from hrm.pay_runs r where r.id = $4
                """, id, m.LockedEmployment, Guid.CreateVersion7(), m.PayRun);
            markers.Add(id.ToString());
            return id;
        }

        var period = await ScalarAsync<Guid>("select pay_period_id from hrm.pay_runs where id = $1", m.PayRun);
        switch (endpoint.Method + " " + endpoint.Pattern)
        {
            case "POST /api/hrm/pay-runs/{id:guid}/holds":
                await TraceRowAsync(m, ct);
                await PayRunStageAsync(m, "calculated", ct);
                await ExecAsync("""
                    insert into hrm.pay_run_employees (id, company_id, pay_run_id, employment_id, period_start, period_end, run_kind, run_status, snapshot, snapshot_hash, validation_flags,
                        status, created_at, created_by, updated_at, updated_by, row_version)
                    select gen_random_uuid(), r.company_id, r.id, $2, p.start_date, p.end_date, r.kind, 'calculated', '{}'::jsonb, '\x00'::bytea, array[]::text[], 'calculated', now(), r.created_by, now(), r.created_by, 1
                    from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.id = $1
                    """, m.PayRun, m.LockedEmployment);
                return ($"/api/hrm/pay-runs/{m.PayRun}/holds", Json(new { employmentId = m.LockedEmployment, reason = "probe" }), markers);
            case "GET /api/hrm/pay-runs/{id:guid}/early-releases":
            {
                // An early salary run of A's own (TEST amounts) with a result and the release it reserved.
                var (run, result, release) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
                await ExecAsync("""
                    insert into hrm.pay_runs (id, company_id, run_no, pay_group_id, pay_period_id, kind, currency_code, stage_log, status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, r.company_id, 'EARLY-' || $1::text, r.pay_group_id, r.pay_period_id, 'early_salary', r.currency_code, '[]'::jsonb, 'created', now(), r.created_by, now(), r.created_by, 1
                    from hrm.pay_runs r where r.id = $2
                    """, run, m.PayRun);
                await ExecAsync("""
                    insert into hrm.pay_results (id, company_id, pay_run_id, employment_id, tax_year, pay_period_id, gross, deductions, net, employer_cost, taxable_income_ytd, tax_ytd,
                        worked_days, paid_days, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, r.company_id, r.id, $2, p.tax_year, p.id, 1, 0, 1, 0, 0, 0, 0, 0, now(), r.created_by, now(), r.created_by, 1
                    from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.id = $3
                    """, result, m.LockedEmployment, run);
                await ExecAsync("""
                    insert into hrm.early_salary_releases (id, company_id, employment_id, pay_run_id, pay_period_id, period_start, period_end, release_date, share_percent, payment_component_id, recovery_component_id, currency_code,
                        status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, r.company_id, $2, r.id, r.pay_period_id, p.start_date, p.end_date, p.start_date, 50, $3, $3, r.currency_code, 'reserved', now(), r.created_by, now(), r.created_by, 1
                    from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.id = $4
                    """, release, m.LockedEmployment, m.OneTime, run);
                markers.AddRange([run.ToString(), result.ToString(), release.ToString()]);
                return ($"/api/hrm/pay-runs/{run}/early-releases", null, markers);
            }

            case "POST /api/hrm/salary-holds/{id:guid}/release":
                return ($"/api/hrm/salary-holds/{await HoldAsync()}/release", Json(new { reason = "probe" }), markers);
            case "GET /api/hrm/salary-hold-views":
                await HoldAsync();
                return ("/api/hrm/salary-hold-views", null, markers);
            case "POST /api/hrm/pay-results/{id:guid}/reverse":
                return ($"/api/hrm/pay-results/{await LockedResultAsync()}/reverse", Json(new { reason = "probe" }), markers);
            case "GET /api/hrm/pay-result-reversal-views":
            {
                var result = await LockedResultAsync();
                var reversal = Guid.CreateVersion7();
                await ExecAsync("""
                    insert into hrm.pay_result_reversals (id, company_id, result_id, reason, approved_by, reversed_at, created_at, created_by)
                    select $1, x.company_id, x.id, 'probe', x.created_by, now(), now(), x.created_by from hrm.pay_results x where x.id = $2
                    """, reversal, result);
                markers.Add(reversal.ToString());
                return ("/api/hrm/pay-result-reversal-views", null, markers);
            }

            case "POST /api/hrm/bonus-batches/preview" or "POST /api/hrm/bonus-batches":
            {
                // A TEST bonus policy (a fixed 100 on the probe's one-time component, off-cycle) covering A's permanent employees.
                var code = await ScalarAsync<string>("select code from hrm.pay_components where id = $1", m.OneTime);
                var policy = await PostAsync(fx.HostA, tokenA, "/api/hrm/policies", new
                {
                    companyId = m.Org.Company, policyType = "bonus", code = "BN" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe TEST bonus" },
                    parameters = new { bonusKind = "ad_hoc", componentCode = code, basis = "fixed_amount", amount = 100, runKind = "off_cycle" },
                }, ct);
                var v1 = policy.GetProperty("versions")[0];
                await OkAsync(fx.HostA, tokenA, $"/api/hrm/policy-versions/{v1.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = "2020-01-01", rowVersion = v1.GetProperty("rowVersion").GetInt64() }, ct);
                var sets = await GetAsync(fx.HostA, tokenA, $"/api/hrm/policy-assignment-sets?companyId={m.Org.Company}&policyType=bonus", ct);
                DateOnly? latest = sets.GetProperty("latestFrom").ValueKind == JsonValueKind.String ? DateOnly.Parse(sets.GetProperty("latestFrom").GetString()!, System.Globalization.CultureInfo.InvariantCulture) : null;
                await OkAsync(fx.HostA, tokenA, "/api/hrm/policy-assignment-sets/activate", new
                {
                    companyId = m.Org.Company, policyType = "bonus", effectiveFrom = (latest ?? new DateOnly(2019, 12, 31)).AddDays(1), basedOn = latest,
                    assignments = new[] { new { policyId = policy.GetProperty("id").GetGuid(), precedence = 1, rule = new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } } } },
                }, ct);
                markers.Add(policy.GetProperty("id").GetGuid().ToString());
                var end = await ScalarAsync<DateTime>("select end_date::timestamp from hrm.pay_periods where id = $1", period);
                return (endpoint.Pattern, Json(new { policyId = policy.GetProperty("id").GetGuid(), payPeriodId = period, asOf = DateOnly.FromDateTime(end) }), markers);
            }

            case "GET /api/hrm/bonus-batches":
            {
                var batch = Guid.CreateVersion7();
                await ExecAsync("""
                    insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, source_id, batch_id, status,
                        created_at, created_by, updated_at, updated_by, row_version)
                    select gen_random_uuid(), r.company_id, $2, r.pay_period_id, $3, 100, r.currency_code, 'bonus', gen_random_uuid(), $4, 'pending', now(), r.created_by, now(), r.created_by, 1
                    from hrm.pay_runs r where r.id = $1
                    """, m.PayRun, m.LockedEmployment, m.OneTime, batch);
                markers.Add(batch.ToString());
                return ($"/api/hrm/bonus-batches?payPeriodId={period}", null, markers);
            }

            case "GET /api/hrm/retro-adjustment-views":
                await AdjustmentAsync();
                return ("/api/hrm/retro-adjustment-views", null, markers);
            case "POST /api/hrm/retro-adjustments/{id:guid}/defer":
            {
                var adjustment = await AdjustmentAsync();
                var next = await ScalarAsync<Guid>("""
                    select n.id from hrm.pay_periods n join hrm.pay_periods p on p.pay_group_id = n.pay_group_id
                    where p.id = $1 and n.start_date > p.end_date and not exists (select 1 from hrm.pay_runs r where r.pay_period_id = n.id) order by n.start_date limit 1
                    """, period);
                var group = await ScalarAsync<Guid>("select pay_group_id from hrm.pay_periods where id = $1", period);
                var open = (await PostAsync(fx.HostA, tokenA, "/api/hrm/pay-runs", new { payGroupId = group, payPeriodId = next }, ct)).GetProperty("id").GetGuid();
                markers.Add(open.ToString());
                return ($"/api/hrm/retro-adjustments/{adjustment}/defer", Json(new { payRunId = open, reason = "probe" }), markers);
            }

            case "POST /api/hrm/retro-adjustments/{id:guid}/cancel":
                return ($"/api/hrm/retro-adjustments/{await AdjustmentAsync()}/cancel", Json(new { reason = "probe" }), markers);
            case "GET /api/hrm/held-releases/waiting":
            {
                // S1.62b: a hold of A's locked run released for a separate run (its result has a net and no payment line).
                await LockedResultAsync();
                var hold = await HoldAsync();
                await ExecAsync("update hrm.salary_holds set status = 'released', released_at = now(), released_by = $2, release_mode = 'separate_run' where id = $1", hold, Guid.CreateVersion7());
                var group = await ScalarAsync<Guid>("select pay_group_id from hrm.pay_runs where id = $1", m.PayRun);
                return ($"/api/hrm/held-releases/waiting?payGroupId={group}", null, markers);
            }

            case "GET /api/hrm/expense-payments/waiting":
            {
                // S1.62b: an approved claim routed payment_batch of an employee of A's pay group in the period, in the group's currency, that no run pays yet.
                var group = await ScalarAsync<Guid>("select pay_group_id from hrm.pay_runs where id = $1", m.PayRun);
                var employee = await ScalarAsync<Guid>("""
                    select a.employment_id from hrm.employment_assignments a join hrm.employments e on e.id = a.employment_id join hrm.pay_periods p on p.id = $2
                    where a.pay_group_id = $1 and a.valid_from <= p.end_date and (a.valid_to is null or a.valid_to > p.start_date) and e.status <> 'cancelled'
                      and e.joining_date <= p.end_date and (e.separation_date is null or e.separation_date >= p.start_date)
                    order by a.employment_id limit 1
                    """, group, period);
                var claim = Guid.CreateVersion7();
                await ExecAsync("""
                    insert into hrm.expense_claims (id, company_id, claim_no, employment_id, currency_code, total_amount, reimburse_via, status, approved_total, payment_status, needs_finance,
                        created_at, created_by, updated_at, updated_by, row_version)
                    select $1, g.company_id, 'PROBE-' || substr(md5(random()::text), 1, 8), $2, g.currency_code, 10, 'payment_batch', 'approved', 10, 'pending', false, now(), g.created_by, now(), g.created_by, 1
                    from hrm.pay_groups g where g.id = $3
                    """, claim, employee, group);
                markers.Add(claim.ToString());
                return ($"/api/hrm/expense-payments/waiting?payGroupId={group}&payPeriodId={period}", null, markers);
            }

            default: // POST /api/hrm/pay-runs/{id:guid}/cancel: an off-cycle run of A's, made before its review
            {
                var run = Guid.CreateVersion7();
                await ExecAsync("""
                    insert into hrm.pay_runs (id, company_id, run_no, pay_group_id, pay_period_id, kind, currency_code, stage_log, status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, r.company_id, 'PROBE-' || substr(md5(random()::text), 1, 8), r.pay_group_id, r.pay_period_id, 'bonus', r.currency_code, '[]'::jsonb, 'created', now(), r.created_by, now(), r.created_by, 1
                    from hrm.pay_runs r where r.id = $2
                    """, run, m.PayRun);
                markers.Add(run.ToString());
                return ($"/api/hrm/pay-runs/{run}/cancel", Json(new { reason = "probe" }), markers);
            }
        }
    }

    private static readonly string[] TaxableFlag = ["taxable"];

    /// <summary>The S1.36b tax endpoints, whose material <see cref="TaxSetupAsync"/> makes.</summary>
    private static readonly HashSet<string> TaxEndpoints = new(StringComparer.Ordinal)
    {
        "GET /api/hrm/me/tax-declarations", "PUT /api/hrm/me/tax-declarations/{taxYear:int}", "POST /api/hrm/me/tax-declarations/{taxYear:int}/submit",
        "GET /api/hrm/tax-declaration-queue", "GET /api/hrm/tax-declaration-views/{id:guid}", "POST /api/hrm/tax-declarations/{id:guid}/lines/{lineId:guid}/decide",
        "GET /api/hrm/employments/{id:guid}/previous-employer-income", "POST /api/hrm/employments/{id:guid}/previous-employer-income",
        "POST /api/hrm/pay/tax/preview", "GET /api/hrm/pay-results/{id:guid}/tax-explanation", "GET /api/hrm/pay/tax/tables", "POST /api/hrm/pay/tax/tables",
        "POST /api/hrm/pay/tax/tables/{id:guid}/correct", "POST /api/hrm/pay-groups/{id:guid}/periods/remove", "GET /api/hrm/pay/exceptions", // G7: corrections in payroll
    };

    /// <summary>
    /// S1.36b: what each tax endpoint needs for its positive control. TEST ONLY, fictional values (codes <c>probe.*</c>, <c>test_*</c>); no statutory value (AS-4).
    /// </summary>
    private async Task<(string Path, string? Body, List<string> Markers)> TaxSetupAsync(Material m, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var key = endpoint.Method + " " + endpoint.Pattern;
        var markers = new List<string>();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
        var year = today.Month >= 7 ? today.Year : today.Year - 1;
        var by = BaselineSeed.SystemUserId;
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        async Task Exec(string sql, params object[] values)
        {
            await using var command = new NpgsqlCommand(sql, c);
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            await command.ExecuteNonQueryAsync(ct);
        }

        // A declaration of an employment with its line (and a clean proof file), written directly: making one through the API needs the employee's own sign-in.
        async Task<(Guid Declaration, Guid Line)> DeclarationAsync(Guid employment, string status, Guid creator)
        {
            var (declaration, line, file) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
            await Exec("""
                insert into hrm.tax_declarations (id, company_id, employment_id, tax_year, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, $2, $3, $4, now(), $5, now(), $5, 1 from hrm.employments where id = $2
                on conflict (employment_id, tax_year) do nothing
                """, declaration, employment, year, status, creator);
            declaration = await AccessScalarAsync<Guid>(c, "select id from hrm.tax_declarations where employment_id = $1 and tax_year = $2", ct, employment, year);
            await Exec("update hrm.tax_declarations set status = $2 where id = $1", declaration, status);
            await Exec("""
                insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, 'hrm.tax_declarations', $2, 'probe.pdf', 'application/pdf', 100, 'probe', 'probe/' || $1::text, 1, true, 'clean', now(), $3, now(), $3, 1 from hrm.tax_declarations where id = $2
                """, file, declaration, by);
            await Exec("""
                insert into hrm.tax_declaration_lines (id, declaration_id, kind, declared_amount, file_ids, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 'test_credit', 100, array[$3]::uuid[], 'pending', now(), $4, now(), $4, 1)
                """, line, declaration, file, creator);
            markers.AddRange([declaration.ToString(), line.ToString()]);
            return (declaration, line);
        }

        switch (key)
        {
            case "PUT /api/hrm/me/tax-declarations/{taxYear:int}":
            {
                // A TEST tax rule for the company's permanent employees (the first employment is one), with the credit kind test_credit.
                var rule = await PostAsync(fx.HostA, tokenA, "/api/hrm/policies", new
                {
                    companyId = m.Org.Company, policyType = "tax_rule", code = "TR" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe TEST tax rule" },
                    parameters = new
                    {
                        taxYearStartMonth = 7, tableDate = "tax_year_start", slabTable = "probe.slab", @base = new { include = TaxableFlag }, projection = "remaining_months_equal",
                        credits = new[] { new { kind = "test_credit", effect = "reduce_tax" } }, surcharge = new { method = "none" }, minimumTax = new { method = "none" },
                        rounding = new { unit = 1, mode = "half_up" }, refundsInMonth = false, refundAtTrueUp = false,
                        irregularPayments = new { kinds = Array.Empty<object>(), arrearsOfEarlierYear = new { treatment = "in_month" } },
                    },
                }, ct);
                var v1 = rule.GetProperty("versions")[0];
                // CR-125: a tax rule version never starts inside a period a run of the company has calculated (other probes of this shared company may have
                // calculated one), so the rule starts the day after the last such period, or in 2020 when there is none.
                var ruleFrom = await AccessScalarAsync<string>(c, """
                    select to_char(coalesce(max(p.end_date) + 1, date '2020-01-01'), 'YYYY-MM-DD') from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id
                    where r.company_id = $1 and r.status not in ('created', 'inputs_imported', 'cancelled')
                    """, ct, m.Org.Company);
                await OkAsync(fx.HostA, tokenA, $"/api/hrm/policy-versions/{v1.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = ruleFrom, rowVersion = v1.GetProperty("rowVersion").GetInt64() }, ct);
                var sets = await GetAsync(fx.HostA, tokenA, $"/api/hrm/policy-assignment-sets?companyId={m.Org.Company}&policyType=tax_rule", ct);
                DateOnly? latest = sets.GetProperty("latestFrom").ValueKind == JsonValueKind.String ? DateOnly.Parse(sets.GetProperty("latestFrom").GetString()!, System.Globalization.CultureInfo.InvariantCulture) : null;
                await OkAsync(fx.HostA, tokenA, "/api/hrm/policy-assignment-sets/activate", new
                {
                    companyId = m.Org.Company, policyType = "tax_rule", effectiveFrom = (latest ?? new DateOnly(2019, 12, 31)).AddDays(1), basedOn = latest,
                    assignments = new[] { new { policyId = rule.GetProperty("id").GetGuid(), precedence = 1, rule = new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } } } },
                }, ct);
                markers.Add(rule.GetProperty("id").GetGuid().ToString());
                return ($"/api/hrm/me/tax-declarations/{year}", Json(new { employmentId = m.Punching, lines = Array.Empty<object>() }), markers); // the probe's own user's employment
            }

            case "POST /api/hrm/me/tax-declarations/{taxYear:int}/submit":
                await DeclarationAsync(m.Punching, "draft", by);
                return ($"/api/hrm/me/tax-declarations/{year}/submit?employmentId={m.Punching}", null, markers);
            case "GET /api/hrm/tax-declaration-views/{id:guid}":
                return ($"/api/hrm/tax-declaration-views/{(await DeclarationAsync(m.Unlinked, "submitted", Guid.CreateVersion7())).Declaration}", null, markers);
            case "POST /api/hrm/tax-declarations/{id:guid}/lines/{lineId:guid}/decide":
            {
                var (declaration, line) = await DeclarationAsync(m.Unlinked, "submitted", Guid.CreateVersion7());
                return ($"/api/hrm/tax-declarations/{declaration}/lines/{line}/decide", Json(new { decision = "verify", verifiedAmount = 100m }), markers);
            }

            case "GET /api/hrm/employments/{id:guid}/previous-employer-income":
                return ($"/api/hrm/employments/{m.Employment}/previous-employer-income", null, markers);
            case "POST /api/hrm/employments/{id:guid}/previous-employer-income":
                return ($"/api/hrm/employments/{m.Employment}/previous-employer-income",
                    Json(new { action = "add", taxYear = year, employerName = "Probe TEST employer " + Guid.NewGuid().ToString("N")[..6], taxableIncome = 1m, taxDeducted = 0m }), markers);
            case "POST /api/hrm/pay/tax/preview":
            {
                await PayRunStageAsync(m, "calculated", ct);
                var table = Guid.CreateVersion7();
                await Exec("""
                    insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
                    values ($1, $3, null, 'tenant', 'slab', '{"en": "Probe TEST"}'::jsonb, '2090-07-01', now(), $2, now(), $2)
                    """, table, by, "probe.slab_" + Guid.NewGuid().ToString("N")[..8]);
                markers.Add(table.ToString());
                return ("/api/hrm/pay/tax/preview", Json(new { runId = m.PayRun, versionIds = new[] { table } }), markers);
            }

            case "GET /api/hrm/pay-results/{id:guid}/tax-explanation":
            {
                var result = await TraceRowAsync(m, ct);
                markers.Add(result.ToString());
                return ($"/api/hrm/pay-results/{result}/tax-explanation", null, markers);
            }

            case "POST /api/hrm/pay/tax/tables":
                return ("/api/hrm/pay/tax/tables", Json(new
                {
                    code = "probe.rate_" + Guid.NewGuid().ToString("N")[..8], kind = "rate", validFrom = "2090-07-01", description = new { en = "Probe TEST rate" },
                    rows = new[] { new { seq = 1, rate = 0.1m } },
                }), markers);
            case "POST /api/hrm/pay/tax/tables/{id:guid}/correct":
            {
                var wrong = Guid.CreateVersion7();
                await Exec("""
                    insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
                    values ($1, $3, $4, 'tenant', 'slab', '{"en": "Probe TEST"}'::jsonb, '2090-07-01', now(), $2, now(), $2)
                    """, wrong, by, "probe.wrong_" + Guid.NewGuid().ToString("N")[..8], m.Org.Company);
                markers.Add(wrong.ToString());
                return ($"/api/hrm/pay/tax/tables/{wrong}/correct", Json(new { takeAway = true, reason = "Probe", rowVersion = 1 }), markers);
            }

            case "POST /api/hrm/pay-groups/{id:guid}/periods/remove":
                await PostAsync(fx.HostA, tokenA, $"/api/hrm/pay-groups/{m.PayGroup}/periods/generate", new { taxYear = 2031 }, ct);
                return ($"/api/hrm/pay-groups/{m.PayGroup}/periods/remove", Json(new { taxYear = 2031 }), markers);

            case "GET /api/hrm/pay/exceptions":
            {
                var why = "probe" + Guid.NewGuid().ToString("N")[..12];
                await Exec("select aud.append_security_event($1, now(), 'hrm.pay_run.reopened', $2::text, 'probe', 'info', $3::jsonb, $4)", Guid.CreateVersion7(), by.ToString(),
                    Json(new { payload = new { kind = "override", pay_run_id = m.PayRun, reason = why } }), by);
                markers.Add(why);
                return (endpoint.Pattern, null, markers);
            }

            default: // the lists: B's own; A's own on its host
                return (endpoint.Pattern, null, markers);
        }
    }

    private static async Task<T> AccessScalarAsync<T>(NpgsqlConnection c, string sql, CancellationToken ct, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, c);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return (T)(await command.ExecuteScalarAsync(ct))!;
    }

    /// <summary>A pay result of A's run with a trace, inserted as the engine writes them (S1.35b's trace probe needs a result; the suite runs no worker).</summary>
    /// <summary>
    /// S1.45: an accounting event of A's company (for the run's own export, of A's run, which is locked first) with A's mapping of its one component; for the file and the reversal A
    /// exports it through its own API first. Returns the path and body the call uses and the ids that must never appear in another customer's answer.
    /// </summary>
    private async Task<(string Path, string? Body, List<string> Markers)> JournalSetupAsync(Material m, ApiEndpoint endpoint, string tokenA, CancellationToken ct)
    {
        var eventId = Guid.CreateVersion7();
        var source = endpoint.Pattern.StartsWith("/api/hrm/pay-runs", StringComparison.Ordinal) ? m.PayRun : Guid.CreateVersion7();
        if (source == m.PayRun)
        {
            await PayRunStageAsync(m, "locked", ct);
        }

        await using (var c = await fx.OpenAdminAsync(fx.CodeA, ct))
        {
            await using var insert = new NpgsqlCommand("""
                insert into itg.accounting_events (id, company_id, source_module, source_type, source_id, posting_version, event_date, currency_code, lines, total_debit, total_credit, supersedes_event_id, created_at, created_by)
                select $1, $2, 'hrm', 'hrm.pay_run', $3, 1, date '2026-11-30', 'PKR',
                       jsonb_build_object('reference', 'PAY-PROBE', 'facts', jsonb_build_array(jsonb_build_object('kind', 'pay_component', 'key', 'PROBE', 'allocation', null, 'project', null, 'amount', '10.0000', 'memo', 'PROBE'))),
                       10, 10, null, now(), u.id from iam.users u where u.is_system limit 1
                """, c);
            insert.Parameters.Add(new NpgsqlParameter { Value = eventId });
            insert.Parameters.Add(new NpgsqlParameter { Value = m.Org.Company });
            insert.Parameters.Add(new NpgsqlParameter { Value = source });
            Assert.Equal(1, await insert.ExecuteNonQueryAsync(ct));
            await using var map = new NpgsqlCommand("""
                insert into itg.account_mappings (id, company_id, source_kind, source_key, allocation_key, debit_account, credit_account, created_at, created_by, updated_at, updated_by)
                select $1, $2, 'pay_component', 'PROBE', null, 'D-PROBE', 'C-PROBE', now(), u.id, now(), u.id from iam.users u where u.is_system limit 1
                on conflict do nothing
                """, c);
            map.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            map.Parameters.Add(new NpgsqlParameter { Value = m.Org.Company });
            await map.ExecuteNonQueryAsync(ct);
        }

        var markers = new List<string> { eventId.ToString() };
        if (endpoint.Pattern == "/api/hrm/pay-runs/{id:guid}/journal/export")
        {
            return ($"/api/hrm/pay-runs/{m.PayRun}/journal/export", Json(new { format = "neutral_csv" }), markers);
        }

        if (endpoint.Pattern == "/api/hrm/journals/exports")
        {
            return ("/api/hrm/journals/exports", Json(new { companyId = m.Org.Company, eventIds = new[] { eventId }, format = "neutral_csv" }), markers);
        }

        var exported = await SendAsync(fx.HostA, tokenA, HttpMethod.Post, "/api/hrm/journals/exports", Json(new { companyId = m.Org.Company, eventIds = new[] { eventId }, format = "neutral_csv" }), hints: false, ct);
        Assert.True(exported.Status == HttpStatusCode.OK, exported.Body);
        var exportId = JsonDocument.Parse(exported.Body).RootElement.GetProperty("id").GetGuid();
        markers.Add(exportId.ToString());
        return endpoint.Pattern.EndsWith("/file", StringComparison.Ordinal)
            ? ($"/api/hrm/journals/exports/{exportId}/file?companyId={m.Org.Company}", null, markers)
            : ($"/api/hrm/journals/events/{eventId}/reverse?companyId={m.Org.Company}", null, markers);
    }

    private async Task<Guid> TraceRowAsync(Material m, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        await using var c = await fx.OpenAdminAsync(fx.CodeA, ct);
        await using var command = new NpgsqlCommand("""
            insert into hrm.pay_results (id, company_id, pay_run_id, employment_id, tax_year, pay_period_id, gross, deductions, net, employer_cost, taxable_income_ytd, tax_ytd,
                worked_days, paid_days, created_at, created_by, updated_at, updated_by, row_version)
            select $1, r.company_id, r.id, $2, p.tax_year, p.id, 1, 0, 1, 0, 0, 0, 0, 0, now(), r.created_by, now(), r.created_by, 1
            from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.id = $3
            """, c);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = m.LockedEmployment });
        command.Parameters.Add(new NpgsqlParameter { Value = m.PayRun });
        Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        await using var trace = new NpgsqlCommand("insert into hrm.pay_traces (result_id, trace, engine_version) values ($1, '{\"format\":\"pay-trace-v1\"}', 'probe')", c);
        trace.Parameters.Add(new NpgsqlParameter { Value = id });
        await trace.ExecuteNonQueryAsync(ct);
        return id;
    }

    private static (string Path, string? Body) Target(ApiEndpoint endpoint, Material m)
    {
        if (PrivacyRoutes.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            return (endpoint.Pattern, null); // S1.53a: PrivacySetupAsync makes the real target
        }

        if (CompanyFundRoutes.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            return (endpoint.Pattern, null); // S1.54d: CompanyFundSetupAsync makes the real target
        }

        if (TaxEndpoints.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            return (endpoint.Pattern, null); // S1.36b: TaxSetupAsync makes the real target
        }

        if (ReviewFormRoute(endpoint.Pattern))
        {
            return (endpoint.Pattern, null); // G30: ReviewFormSetupAsync makes the real target
        }

        if (OffCycleEndpoints.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            return (endpoint.Pattern, null); // S1.39b: OffCycleSetupAsync makes the real target
        }

        if (SettlementEndpoints.Contains(endpoint.Method + " " + endpoint.Pattern))
        {
            return (endpoint.Pattern, null); // S1.43: SettlementSetupAsync makes the real target
        }

        var p = $"/api/hrm/persons/{m.Person}";
        return (endpoint.Method + " " + endpoint.Pattern) switch
        {
            "POST /api/hrm/persons" => ("/api/hrm/persons", Json(new { firstName = "Probe" + Guid.NewGuid().ToString("N")[..8], gender = "unspecified" })),
            "PUT /api/hrm/persons/{id:guid}" => (p, Json(new { lastName = "Changed", rowVersion = m.PersonVersion })),
            "POST /api/hrm/persons/{id:guid}/merge" => ($"{p}/merge", Json(new { intoPersonId = m.Into, reason = "probe" })),
            "POST /api/hrm/persons/{id:guid}/identifiers" => ($"{p}/identifiers", Json(new { kind = "passport", countryCode = "PK", value = "PX" + Random.Shared.Next(1_000_000, 9_999_999) })),
            "PUT /api/hrm/persons/{id:guid}/identifiers/{rowId:guid}" => ($"{p}/identifiers/{m.Identifier}", Json(new { issueDate = "2020-01-01", rowVersion = m.IdentifierVersion })),
            "DELETE /api/hrm/persons/{id:guid}/identifiers/{rowId:guid}" => ($"{p}/identifiers/{m.Identifier}?rowVersion={m.IdentifierVersion}", null),
            "GET /api/hrm/persons/{id:guid}/identifiers/{rowId:guid}/value" => ($"{p}/identifiers/{m.Identifier}/value", null),
            "POST /api/hrm/persons/{id:guid}/contacts" => ($"{p}/contacts", Json(new { kind = "phone", value = "021-1234567" })),
            "PUT /api/hrm/persons/{id:guid}/contacts/{rowId:guid}" => ($"{p}/contacts/{m.Contact}", Json(new { value = "0300-0000001", rowVersion = m.ContactVersion })),
            "DELETE /api/hrm/persons/{id:guid}/contacts/{rowId:guid}" => ($"{p}/contacts/{m.Contact}?rowVersion={m.ContactVersion}", null),
            "POST /api/hrm/persons/{id:guid}/addresses" => ($"{p}/addresses", Json(new { kind = "mailing", address = new { line1 = "PO Box 1" }, validFrom = "2024-01-01" })),
            "PUT /api/hrm/persons/{id:guid}/addresses/{rowId:guid}" => ($"{p}/addresses/{m.Address}", Json(new { address = new { line1 = "Changed" }, rowVersion = m.AddressVersion })),
            "DELETE /api/hrm/persons/{id:guid}/addresses/{rowId:guid}" => ($"{p}/addresses/{m.Address}?rowVersion={m.AddressVersion}", null),
            "POST /api/hrm/persons/{id:guid}/relations" => ($"{p}/relations", Json(new { relation = "child", fullName = "Probe Child", isDependent = true })),
            "PUT /api/hrm/persons/{id:guid}/relations/{rowId:guid}" => ($"{p}/relations/{m.Relation}", Json(new { fullName = "Changed", rowVersion = m.RelationVersion })),
            "DELETE /api/hrm/persons/{id:guid}/relations/{rowId:guid}" => ($"{p}/relations/{m.Relation}?rowVersion={m.RelationVersion}", null),
            "POST /api/hrm/persons/{id:guid}/qualifications" => ($"{p}/qualifications", Json(new { kind = "language", title = "Urdu" })),
            "PUT /api/hrm/persons/{id:guid}/qualifications/{rowId:guid}" => ($"{p}/qualifications/{m.Qualification}", Json(new { title = "Changed", rowVersion = m.QualificationVersion })),
            "DELETE /api/hrm/persons/{id:guid}/qualifications/{rowId:guid}" => ($"{p}/qualifications/{m.Qualification}?rowVersion={m.QualificationVersion}", null),
            "GET /api/hrm/duplicates" => ("/api/hrm/duplicates", null),
            "POST /api/hrm/duplicates/{id:guid}/distinct" => ($"/api/hrm/duplicates/{m.Case}/distinct", Json(new { note = "probe", rowVersion = m.CaseVersion })),
            "GET /api/hrm/person-catalogue" => ("/api/hrm/person-catalogue", null),

            // S1.20b employments: a hire into A's company (B has no such company), and actions on A's employments.
            "POST /api/hrm/employments" => ("/api/hrm/employments", Json(HireBody(m.Org, "Hire"))),
            "POST /api/hrm/employments/{id:guid}/events" => ($"/api/hrm/employments/{m.Employment}/events", Json(Acting(m.EmploymentVersion))),
            "POST /api/hrm/employments/{id:guid}/events/check" => ($"/api/hrm/employments/{m.Employment}/events/check", Json(Acting(m.EmploymentVersion))),
            "GET /api/hrm/employments/{id:guid}/as-of" => ($"/api/hrm/employments/{m.Employment}/as-of?date=2025-01-01", null),
            "GET /api/hrm/employments/{id:guid}/timeline" => ($"/api/hrm/employments/{m.Employment}/timeline", null),
            "PUT /api/hrm/employments/{id:guid}/custom" => ($"/api/hrm/employments/{m.Unlinked}/custom", Json(new { custom = new Dictionary<string, object?>(), rowVersion = m.UnlinkedVersion })),
            "PUT /api/hrm/employments/{id:guid}/user" => ($"/api/hrm/employments/{m.Unlinked}/user", Json(new { userId = m.FreeUser, rowVersion = m.UnlinkedVersion })),
            "DELETE /api/hrm/employments/{id:guid}/user" => ($"/api/hrm/employments/{m.Employment}/user?rowVersion={m.EmploymentVersion}", null),
            "GET /api/hrm/employment-catalogue" => ("/api/hrm/employment-catalogue", null),
            // S1.21a: B's own employee list is served and never shows A's employees (the search names A's probe person).
            "GET /api/hrm/employee-list" => ("/api/hrm/employee-list?limit=50", null),

            // S1.22a positions: a position in A's company and unit, actions on A's position, the strength exception of A's employment.
            "POST /api/hrm/positions" => ("/api/hrm/positions", Json(new { companyId = m.Org.Company, positionCode = "POS-" + Guid.NewGuid().ToString("N")[..10], title = "Probe post", orgUnitId = m.Org.OrgUnit, validFrom = "2020-01-01" })),
            "POST /api/hrm/positions/{id:guid}/changes" => ($"/api/hrm/positions/{m.Position}/changes", Json(new { effectiveDate = "2024-01-01", title = "Changed post", rowVersion = m.PositionVersion })),
            "POST /api/hrm/positions/{id:guid}/close" => ($"/api/hrm/positions/{m.Position}/close", Json(new { effectiveDate = "2030-01-01", rowVersion = m.PositionVersion })),
            "GET /api/hrm/positions/{id:guid}/holders" => ($"/api/hrm/positions/{m.Position}/holders", null),
            "GET /api/hrm/org-model" => ("/api/hrm/org-model", null),
            "GET /api/hrm/strength-report" => ($"/api/hrm/strength-report?companyId={m.Org.Company}", null),
            "GET /api/hrm/strength-report/drill" => ($"/api/hrm/strength-report/drill?companyId={m.Org.Company}&unitId={m.Org.OrgUnit}", null),
            "GET /api/hrm/strength-report/export" => ($"/api/hrm/strength-report/export?companyId={m.Org.Company}", null),
            "GET /api/hrm/org-chart" => ($"/api/hrm/org-chart?companyId={m.Org.Company}", null),
            "POST /api/hrm/org-chart/export" => ("/api/hrm/org-chart/export", Json(new { companyId = m.Org.Company, format = "csv" })),
            "POST /api/hrm/strength-exceptions" => ("/api/hrm/strength-exceptions", Json(new { employmentId = m.Employment, orgUnitId = m.Org.OrgUnit, effectiveDate = "2025-06-01", reason = "Probe cover" })),
            // S1.20c: a transfer of A's employment to A's second company, a rehire from A's former employment, contracts and probation.
            "POST /api/hrm/employments/{id:guid}/transfer" => ($"/api/hrm/employments/{m.Employment}/transfer", Json(Transfer(m))),
            "POST /api/hrm/employments/{id:guid}/transfer/check" => ($"/api/hrm/employments/{m.Employment}/transfer/check", Json(Transfer(m))),
            "POST /api/hrm/employments/{id:guid}/rehire" => ($"/api/hrm/employments/{m.Former}/rehire", Json(new
            {
                joiningDate = "2025-03-01", employeeType = "permanent", assignment = new { orgUnitId = m.Org.OrgUnit, branchId = m.Org.Branch, title = "Rehired probe" },
            })),
            "POST /api/hrm/employments/{id:guid}/contracts" => ($"/api/hrm/employments/{m.Employment}/contracts", Json(new { startDate = "2025-01-01", endDate = "2025-12-31", terms = new { hours = "40" } })),
            "POST /api/hrm/contracts/{id:guid}/renew" => ($"/api/hrm/contracts/{m.Contract}/renew", Json(new { endDate = "2026-12-31", rowVersion = m.ContractVersion })),
            "POST /api/hrm/employments/{id:guid}/probation/extend" => ($"/api/hrm/employments/{m.Employment}/probation/extend", Json(new { extendedTo = "2026-12-31", rowVersion = m.ProbationVersion })),
            "POST /api/hrm/employments/{id:guid}/probation/confirm" => ($"/api/hrm/employments/{m.Employment}/probation/confirm", Json(new { rowVersion = m.EmploymentVersion })),
            "POST /api/hrm/employments/{id:guid}/probation/not-confirm" => ($"/api/hrm/employments/{m.Employment}/probation/not-confirm", Json(new { rowVersion = m.ProbationVersion })),

            // S1.20d: payment accounts (a change is held for a second person: 202) and statutory registrations of A's employment.
            "GET /api/hrm/employments/{id:guid}/bank-accounts" => ($"/api/hrm/employments/{m.Employment}/bank-accounts", null),
            "POST /api/hrm/employments/{id:guid}/bank-accounts" => ($"/api/hrm/employments/{m.Employment}/bank-accounts", Json(new
            {
                changes = new[] { new { action = "add", paymentMode = "cheque", splitKind = "percent", splitValue = 10m, priority = 5 } },
                reason = "probe",
            })),
            "GET /api/hrm/bank-accounts/{id:guid}/reveal" => ($"/api/hrm/bank-accounts/{m.BankAccount}/reveal", null),
            "GET /api/hrm/employments/{id:guid}/statutory-registrations" => ($"/api/hrm/employments/{m.Employment}/statutory-registrations", null),
            "POST /api/hrm/employments/{id:guid}/statutory-registrations" => ($"/api/hrm/employments/{m.Employment}/statutory-registrations", Json(new
            {
                scheme = "pf" + string.Concat(Enumerable.Range(0, 6).Select(_ => (char)('a' + Random.Shared.Next(26)))), isApplicable = true,
            })),
            "PUT /api/hrm/statutory-registrations/{id:guid}" => ($"/api/hrm/statutory-registrations/{m.Registration}", Json(new { registrationNo = "PROBE-1", rowVersion = m.RegistrationVersion })),
            "DELETE /api/hrm/statutory-registrations/{id:guid}" => ($"/api/hrm/statutory-registrations/{m.Registration}?rowVersion={m.RegistrationVersion}", null),
            "GET /api/hrm/statutory-registrations/{id:guid}/reveal" => ($"/api/hrm/statutory-registrations/{m.Registration}/reveal", null),

            // S1.23a: the policy framework (A's policy, draft, company and employment).
            "GET /api/hrm/policy-types" => ("/api/hrm/policy-types", null),
            "POST /api/hrm/policies" => ("/api/hrm/policies", Json(new { companyId = m.Org.Company, policyType = "probation", code = "PB" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe" }, parameters = new { months = 2 } })),
            "GET /api/hrm/policies/{id:guid}/uses" => ($"/api/hrm/policies/{m.Policy}/uses", null), // S1.74d2
            "GET /api/hrm/policies/{id:guid}/detail" => ($"/api/hrm/policies/{m.Policy}/detail", null),
            "PUT /api/hrm/policies/{id:guid}/name" => ($"/api/hrm/policies/{m.Policy}/name", Json(new { name = new { en = "Renamed" }, rowVersion = m.PolicyVersion })),
            "POST /api/hrm/policies/{id:guid}/versions" => ($"/api/hrm/policies/{m.Policy}/versions", Json(new { parameters = new { months = 4 } })),
            "POST /api/hrm/policies/{id:guid}/retire" => ($"/api/hrm/policies/{m.DraftPolicy}/retire", Json(new { effectiveFrom = "2025-01-01", rowVersion = m.DraftPolicyVersion })),
            "PUT /api/hrm/policy-versions/{id:guid}/parameters" => ($"/api/hrm/policy-versions/{m.Draft}/parameters", Json(new { parameters = new { bands = new[] { new { serviceMonthsFrom = 0, days = 60 } } }, rowVersion = m.DraftVersion })),
            "DELETE /api/hrm/policy-versions/{id:guid}/draft" => ($"/api/hrm/policy-versions/{m.Draft}/draft?rowVersion={m.DraftVersion}", null),
            "GET /api/hrm/policy-versions/{id:guid}/changes" => ($"/api/hrm/policy-versions/{m.Draft}/changes", null), // S1.74d2
            "POST /api/hrm/policy-versions/{id:guid}/activate" => ($"/api/hrm/policy-versions/{m.Draft}/activate", Json(new { effectiveFrom = "2024-01-01", rowVersion = m.DraftVersion })),
            "GET /api/hrm/policy-assignment-sets" => ($"/api/hrm/policy-assignment-sets?companyId={m.Org.Company}&policyType=probation", null),
            "POST /api/hrm/policy-assignment-sets/check" => ("/api/hrm/policy-assignment-sets/check", Json(SetBody(m))),
            "POST /api/hrm/policy-assignment-sets/activate" => ("/api/hrm/policy-assignment-sets/activate", Json(SetBody(m))),
            // S1.73a: simulation of a policy change (A's company and draft; read only).
            "POST /api/hrm/policies/simulate" => ("/api/hrm/policies/simulate", Json(new { companyId = m.Org.Company, policyType = "probation", assignments = Array.Empty<object>() })),
            // S1.73a: the employee's own request for a copy of their data (the token user is A's own employee user of the probe: it names no person).
            "POST /api/hrm/me/data-export" => ("/api/hrm/me/data-export", Json(new { reason = "probe", language = "en" })),
            "GET /api/hrm/me/data-export" => ("/api/hrm/me/data-export", null), // S1.89b: the token user's own copy requests
            "POST /api/hrm/policies/pack-impact" => ("/api/hrm/policies/pack-impact", Json(new { packId })),
            "GET /api/hrm/policy-resolution" => ($"/api/hrm/policy-resolution?employmentId={m.Employment}&policyType=probation", null),
            // S1.27a: punches of the token user's own employment, a kiosk punch for a mapped badge, a QR scan of A's location, A's QR code, the events batch of A's employment.
            "POST /api/hrm/attendance/events" => ("/api/hrm/attendance/events", Json(new
            {
                events = new[] { new { employmentId = m.Employment, eventAt = DateTimeOffset.UtcNow.AddHours(-1), direction = "in", source = "hr_entry", idempotencyKey = "probe-" + Guid.NewGuid().ToString("N") } },
            })),
            "POST /api/hrm/attendance/punch" => ("/api/hrm/attendance/punch", Json(new { direction = "in", idempotencyKey = "probe-" + m.Punching, companyId = m.Org.Company })),
            "POST /api/hrm/attendance/qr-punch" => ("/api/hrm/attendance/qr-punch", Json(new { code = m.QrCode, direction = "in", idempotencyKey = "probe-qr-" + m.Punching })),
            "GET /api/hrm/attendance/my-day" => ("/api/hrm/attendance/my-day", null),
            "GET /api/hrm/attendance/qr-locations" => ($"/api/hrm/attendance/qr-locations?companyId={m.Org.Company}", null),
            "GET /api/hrm/attendance/qr-code" => ($"/api/hrm/attendance/qr-code?companyId={m.Org.Company}&locationId={m.Location}", null),
            // S1.34a: pay groups, the periods of a tax year, the calendar and the readiness checklist of A's group and period.
            "POST /api/hrm/pay-groups" => ("/api/hrm/pay-groups", Json(new
            {
                companyId = m.Org.Company, code = "PG" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe group" }, frequency = "monthly", taxYearStartMonth = 7,
            })),
            "PUT /api/hrm/pay-groups/{id:guid}" => ($"/api/hrm/pay-groups/{m.PayGroup}", Json(new { cutOffDay = 2, rowVersion = m.PayGroupVersion })),
            "POST /api/hrm/pay-groups/{id:guid}/periods/generate" => ($"/api/hrm/pay-groups/{m.PayGroup}/periods/generate", Json(new { taxYear = 2030 })),
            "PUT /api/hrm/pay-periods/{id:guid}" => ($"/api/hrm/pay-periods/{m.Period}", Json(new { cutOffDate = m.PeriodCutOff, rowVersion = m.PeriodVersion })),
            // S1.62a: parallel-run lists and mappings; the record routes are re-pointed at A's comparison by ParallelSetupAsync.
            "GET /api/hrm/parallel-runs" => ($"/api/hrm/parallel-runs?companyId={m.Org.Company}", null),
            "GET /api/hrm/parallel-mappings" => ($"/api/hrm/parallel-mappings?companyId={m.Org.Company}", null),
            "POST /api/hrm/parallel-mappings" => ("/api/hrm/parallel-mappings", Json(new { companyId = m.Org.Company, kind = "component", legacyCode = "PROBE" + Guid.NewGuid().ToString("N")[..8], isNet = true, validFrom = "2020-01-01" })),
            "POST /api/hrm/parallel-mappings/import" => ("/api/hrm/parallel-mappings/import", Json(new { companyId = m.Org.Company, csv = "kind,legacy_code,target,from\ncomponent,PROBE" + Guid.NewGuid().ToString("N")[..8] + ",net,2020-01-01\n", preview = true })),
            // S1.44a: pay ranges and the compa-ratio report.
            "GET /api/hrm/comp/bands" => ($"/api/hrm/comp/bands?companyId={m.Org.Company}", null),
            "POST /api/hrm/comp/bands" => ("/api/hrm/comp/bands", Json(new { companyId = m.Org.Company, gradeId = m.CompGrade, minimum = 100m, midpoint = 150m, maximum = 200m, validFrom = "2030-01-01" })),
            // S1.44a: increment cycles; the record routes are re-pointed at A's cycle and proposal by IncrementSetupAsync.
            "GET /api/hrm/comp/increment-cycles" => ($"/api/hrm/comp/increment-cycles?companyId={m.Org.Company}", null),
            "POST /api/hrm/comp/increment-cycles" => ("/api/hrm/comp/increment-cycles", Json(new
            {
                companyId = m.Org.Company, name = "Probe cycle " + Guid.NewGuid().ToString("N")[..8], effectiveDate = "2031-01-01", basisComponentId = m.Component,
                eligibilityRule = new { conditions = new[] { new { attribute = "unit", @operator = "equals", values = new[] { m.Org.OrgUnit } } } },
            })),
            "GET /api/hrm/comp/increment-cycles/{id:guid}" => ($"/api/hrm/comp/increment-cycles/{Guid.Empty}", null),
            "PUT /api/hrm/comp/increment-cycles/{id:guid}" => ($"/api/hrm/comp/increment-cycles/{Guid.Empty}", Json(new { name = "Renamed probe cycle" })),
            "POST /api/hrm/comp/increment-cycles/{id:guid}/move" => ($"/api/hrm/comp/increment-cycles/{Guid.Empty}/move", Json(new { action = "open" })),
            "POST /api/hrm/comp/increment-cycles/{id:guid}/generate" => ($"/api/hrm/comp/increment-cycles/{Guid.Empty}/generate", Json(new { preview = true })),
            "GET /api/hrm/comp/increment-cycles/{id:guid}/proposals" => ($"/api/hrm/comp/increment-cycles/{Guid.Empty}/proposals", null),
            "POST /api/hrm/comp/increment-cycles/{id:guid}/exception" => ($"/api/hrm/comp/increment-cycles/{Guid.Empty}/exception", Json(new { reason = "probe" })),
            "POST /api/hrm/comp/increment-cycles/{id:guid}/apply" => ($"/api/hrm/comp/increment-cycles/{Guid.Empty}/apply", null),
            "POST /api/hrm/comp/increment-proposals/{id:guid}/recommend" => ($"/api/hrm/comp/increment-proposals/{Guid.Empty}/recommend", Json(new { proposedPercent = 5m })),
            "POST /api/hrm/comp/increment-proposals/{id:guid}/review" => ($"/api/hrm/comp/increment-proposals/{Guid.Empty}/review", Json(new { decision = "return" })),
            // S1.44a items 3 and 4: benefits and the allowance report; the other customer's calls name A's company, plan, employment and claim ids (a made-up id finds nothing in B either).
            "GET /api/hrm/comp/benefit-plans" => ($"/api/hrm/comp/benefit-plans?companyId={m.Org.Company}", null),
            "POST /api/hrm/comp/benefit-plans" => ("/api/hrm/comp/benefit-plans", Json(new
            {
                companyId = m.Org.Company, code = "PROBE" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe plan" }, kind = "medical",
                eligibilityRule = new { conditions = Array.Empty<object>() }, coverage = new { dependentsAllowed = true },
            })),
            "PUT /api/hrm/comp/benefit-plans/{id:guid}" => ($"/api/hrm/comp/benefit-plans/{Guid.Empty}", Json(new { provider = "Probe provider" })),
            "GET /api/hrm/comp/benefit-enrollments" => ($"/api/hrm/comp/benefit-enrollments?companyId={m.Org.Company}&employmentId={m.Unlinked}", null),
            "POST /api/hrm/comp/benefit-enrollments" => ("/api/hrm/comp/benefit-enrollments", Json(new { planId = Guid.CreateVersion7(), employmentId = m.Unlinked, validFrom = "2031-01-01" })),
            "POST /api/hrm/comp/benefit-enrollments/{id:guid}/change" => ($"/api/hrm/comp/benefit-enrollments/{Guid.Empty}/change", Json(new { validFrom = "2031-06-01" })),
            "POST /api/hrm/comp/benefit-enrollments/{id:guid}/end" => ($"/api/hrm/comp/benefit-enrollments/{Guid.Empty}/end", Json(new { validTo = "2031-06-01" })),
            "GET /api/hrm/comp/benefit-claims" => ($"/api/hrm/comp/benefit-claims?companyId={m.Org.Company}&employmentId={m.Unlinked}", null),
            "POST /api/hrm/comp/benefit-claims" => ("/api/hrm/comp/benefit-claims", Json(new { enrollmentId = Guid.CreateVersion7(), claimDate = "2026-02-01", amountClaimed = 100m })),
            "POST /api/hrm/comp/benefit-claims/{id:guid}/decide" => ($"/api/hrm/comp/benefit-claims/{Guid.Empty}/decide", Json(new { decision = "approve", amountApproved = 100m })),
            "POST /api/hrm/comp/benefit-claims/{id:guid}/paid" => ($"/api/hrm/comp/benefit-claims/{Guid.Empty}/paid", null),
            "POST /api/hrm/comp/benefit-claims/{id:guid}/payment" => ($"/api/hrm/comp/benefit-claims/{Guid.Empty}/payment", Json(new { way = "payment_run", reason = "TEST" })),
            "GET /api/hrm/my/benefits" => ("/api/hrm/my/benefits", null),
            // S1.66d: the employee's internal postings; the real path and body come from InternalJobSetupAsync.
            "GET /api/hrm/me/internal-jobs" or "GET /api/hrm/me/internal-jobs/{id:guid}" or "POST /api/hrm/me/internal-jobs/{id:guid}/apply"
                or "GET /api/hrm/me/internal-applications" or "POST /api/hrm/me/internal-applications/{id:guid}/withdraw" => (endpoint.Pattern, null),
            // S1.44b: the provident fund, the liability accruals and the total rewards statements of A's unlinked employment.
            "POST /api/hrm/pf/accounts/{id:guid}/close" => ($"/api/hrm/pf/accounts/{Guid.Empty}/close", null),
            "GET /api/hrm/pf/accounts/{id:guid}/statement" => ($"/api/hrm/pf/accounts/{Guid.Empty}/statement", null),
            "GET /api/hrm/pf/accounts/{id:guid}/statement/file" => ($"/api/hrm/pf/accounts/{Guid.Empty}/statement/file", null),
            "POST /api/hrm/pf/accounts/{id:guid}/entries" => ($"/api/hrm/pf/accounts/{Guid.Empty}/entries", Json(new { kind = "adjustment", amount = 1m, date = "2020-01-02", reason = "Probe" })),
            "POST /api/hrm/liabilities/accrue" => ("/api/hrm/liabilities/accrue", Json(new { payPeriodId = m.PayRunPeriod, preview = true })),
            "GET /api/hrm/pf/accounts" => ($"/api/hrm/pf/accounts?companyId={m.Org.Company}&employmentId={m.Unlinked}", null),
            "POST /api/hrm/pf/accounts" => ("/api/hrm/pf/accounts", Json(new { employmentId = m.Unlinked, schemeCode = "probe_pf", openedOn = "2019-01-01" })),
            "POST /api/hrm/pf/allocations" => ("/api/hrm/pf/allocations", Json(new { companyId = m.Org.Company, schemeCode = "probe_pf", ratePercent = 2m, date = "2020-01-02", preview = true })),
            "GET /api/hrm/my/provident-fund" => ("/api/hrm/my/provident-fund", null),
            "GET /api/hrm/liabilities" => ($"/api/hrm/liabilities?companyId={m.Org.Company}&employmentId={m.Unlinked}", null),
            "GET /api/hrm/liabilities/summary" => ($"/api/hrm/liabilities/summary?companyId={m.Org.Company}", null),
            "GET /api/hrm/rewards/{employmentId:guid}/{year:int}" => ($"/api/hrm/rewards/{m.Unlinked}/2031", null),
            "GET /api/hrm/rewards/{employmentId:guid}/{year:int}/file" => ($"/api/hrm/rewards/{m.Unlinked}/2031/file", null),
            "GET /api/hrm/my/rewards" => ("/api/hrm/my/rewards", null),
            "GET /api/hrm/comp/allowance-report" => ($"/api/hrm/comp/allowance-report?companyId={m.Org.Company}", null),
            "GET /api/hrm/comp/band-report" => ($"/api/hrm/comp/band-report?companyId={m.Org.Company}&basisComponentId={m.Component}", null),
            "GET /api/hrm/pay-calendar" => ("/api/hrm/pay-calendar", null),
            "GET /api/hrm/pay/companies" => ("/api/hrm/pay/companies", null),
            "GET /api/hrm/pay-periods/{id:guid}/rates" => ($"/api/hrm/pay-periods/{m.Period}/rates", null),
            "GET /api/hrm/pay-periods/{id:guid}/reference-rates" => ($"/api/hrm/pay-periods/{m.Period}/reference-rates?currency=USD", null),
            "POST /api/hrm/pay-periods/{id:guid}/rates" => ($"/api/hrm/pay-periods/{m.Period}/rates", Json(new { fromCurrency = "QZX", rate = 2.5m, rateDate = "2024-07-31", source = "TEST probe" })),
            "GET /api/hrm/employments/{id:guid}/loan-transfer" => ($"/api/hrm/employments/{m.Mover}/loan-transfer", null),
            "POST /api/hrm/employments/{id:guid}/loan-transfer" => ($"/api/hrm/employments/{m.Mover}/loan-transfer", Json(new { })),
            "GET /api/hrm/pay-periods/{id:guid}/readiness" => ($"/api/hrm/pay-periods/{m.Period}/readiness", null),
            // S1.34b: components with versions, formula check, salary structures, and the compensation of A's employment.
            "POST /api/hrm/pay-components" => ("/api/hrm/pay-components", Json(new { companyId = m.Org.Company, code = "C" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe component" }, kind = "earning", payslipOrder = 1 })),
            "PUT /api/hrm/pay-components/{id:guid}" => ($"/api/hrm/pay-components/{m.Component}", Json(new { nameI18n = new { en = "Renamed probe component" }, rowVersion = m.ComponentVersion })),
            "POST /api/hrm/pay-components/{id:guid}/versions" => ($"/api/hrm/pay-components/{m.Component}/versions", Json(new { validFrom = "2030-01-01", method = "fixed", proRataRule = "none", statutoryFlags = new { taxable = true } })),
            "GET /api/hrm/pay-components/{id:guid}/detail" => ($"/api/hrm/pay-components/{m.Component}/detail", null),
            "POST /api/hrm/pay-formulas/check" => ("/api/hrm/pay-formulas/check", Json(new { companyId = m.Org.Company, formula = "1 + 1" })),
            "POST /api/hrm/salary-structures" => ("/api/hrm/salary-structures", Json(new { companyId = m.Org.Company, code = "S" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe structure" } })),
            "PUT /api/hrm/salary-structures/{id:guid}" => ($"/api/hrm/salary-structures/{m.Structure}", Json(new { nameI18n = new { en = "Renamed probe structure" }, rowVersion = m.StructureVersion })),
            "GET /api/hrm/salary-structures/{id:guid}/detail" => ($"/api/hrm/salary-structures/{m.Structure}/detail", null),
            "POST /api/hrm/employments/{id:guid}/compensation" => ($"/api/hrm/employments/{m.Employment}/compensation", Json(new { structureId = m.Structure, validFrom = "2030-01-01", reasonCode = "initial_pay", lines = new[] { new { componentId = m.Component, amount = 1m } } })),
            "GET /api/hrm/employments/{id:guid}/compensation" => ($"/api/hrm/employments/{m.Employment}/compensation", null),
            // S1.28a: shifts, the weekly-off days of A's employment, and A's draft roster with one working day.
            "POST /api/hrm/shifts" => ("/api/hrm/shifts", Json(new
            {
                companyId = m.Org.Company, code = "SH" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe shift" }, shiftType = "fixed", startTime = "08:00", endTime = "16:00", crossesMidnight = false, minFullDayMinutes = 420,
            })),
            "PUT /api/hrm/shifts/{id:guid}" => ($"/api/hrm/shifts/{m.Shift}", Json(new { nameI18n = new { en = "Renamed probe shift" }, rowVersion = m.ShiftVersion })),
            "GET /api/hrm/employments/{id:guid}/weekly-off" => ($"/api/hrm/employments/{m.Employment}/weekly-off?from=2030-03-04&to=2030-03-10", null),
            "POST /api/hrm/rosters" => ("/api/hrm/rosters", Json(new { companyId = m.Org.Company, name = "Probe roster", orgUnitId = m.Org.OrgUnit, periodStart = "2030-04-01", periodEnd = "2030-04-07" })),
            "PUT /api/hrm/rosters/{id:guid}" => ($"/api/hrm/rosters/{m.Roster}", Json(new { name = "Renamed probe roster", rowVersion = m.RosterVersion })),
            "POST /api/hrm/rosters/{id:guid}/assign" => ($"/api/hrm/rosters/{m.Roster}/assign", Json(new { shiftId = m.Shift, employmentIds = new[] { m.Employment } })),
            "POST /api/hrm/rosters/{id:guid}/copy-forward" => ($"/api/hrm/rosters/{m.Roster}/copy-forward", Json(new { })),
            "PUT /api/hrm/rosters/{id:guid}/days" => ($"/api/hrm/rosters/{m.Roster}/days", Json(new { changes = new[] { new { employmentId = m.Employment, workDate = "2030-03-05", dayType = "weekly_off" } } })),
            "GET /api/hrm/rosters/{id:guid}/checks" => ($"/api/hrm/rosters/{m.Roster}/checks", null),
            "POST /api/hrm/rosters/{id:guid}/publish" => ($"/api/hrm/rosters/{m.Roster}/publish", Json(new { rowVersion = m.RosterVersion })),
            "POST /api/hrm/rosters/{id:guid}/ready" => ($"/api/hrm/rosters/{m.Roster}/ready", Json(new { rowVersion = m.RosterVersion })), // G25
            "DELETE /api/hrm/rosters/{id:guid}" => ($"/api/hrm/rosters/{m.Roster}?rowVersion={m.RosterVersion}", null),
            "GET /api/hrm/shifts/planned" => ($"/api/hrm/shifts/planned?employment={m.Employment}&from=2030-03-04&to=2030-03-10", null),
            "GET /api/hrm/attendance/duty-places" => ($"/api/hrm/attendance/duty-places?employment={m.Employment}", null),
            // S1.28b: holidays with Hijri dates, an employment's holidays and optional-holiday choice, and the effective shift of a day.
            "GET /api/hrm/holidays" => ($"/api/hrm/holidays?companyId={m.Org.Company}&year=2030", null),
            "GET /api/hrm/employments/{id:guid}/holidays" => ($"/api/hrm/employments/{m.Employment}/holidays?year=2030", null),
            "PUT /api/hrm/employments/{id:guid}/optional-holidays" => ($"/api/hrm/employments/{m.Employment}/optional-holidays", Json(new { year = 2030, holidayIds = Array.Empty<Guid>() })),
            "GET /api/hrm/shifts/effective" => ($"/api/hrm/shifts/effective?employment={m.Employment}&date=2030-03-04", null),
            // S1.27b: devices, the signed push, device-user mapping, removal tasks, unmapped punches and the punch log.
            "GET /api/hrm/attendance/devices" => ($"/api/hrm/attendance/devices?companyId={m.Org.Company}", null),
            "POST /api/hrm/attendance/devices" => ("/api/hrm/attendance/devices", Json(new { companyId = m.Org.Company, locationId = m.Location, serialNo = "SN" + Guid.NewGuid().ToString("N")[..10], provider = "generic_push", credentials = PushSecret })),
            "PUT /api/hrm/attendance/devices/{id:guid}" => ($"/api/hrm/attendance/devices/{m.PushDevice}", Json(new { model = "Probe model", rowVersion = m.PushDeviceVersion })),
            "POST /api/hrm/attendance/devices/{id:guid}/sync" => ($"/api/hrm/attendance/devices/{m.PullDevice}/sync", null),
            "POST /api/hrm/attendance/devices/{id:guid}/push" => ($"/api/hrm/attendance/devices/{m.PushDevice}/push", Json(new { records = new[] { new { userNo = m.MapNo, at = "2030-01-01T08:00:00+05:00", direction = "in" } } })),
            "GET /api/hrm/attendance/device-maps" => ($"/api/hrm/attendance/device-maps?companyId={m.Org.Company}", null),
            "POST /api/hrm/attendance/device-maps" => ("/api/hrm/attendance/device-maps", Json(new { companyId = m.Org.Company, deviceId = m.PushDevice, deviceUserNo = "P" + Guid.NewGuid().ToString("N")[..10], employmentId = m.Employment, consentDate = "2024-01-01" })),
            "POST /api/hrm/attendance/device-maps/{id:guid}/end" => ($"/api/hrm/attendance/device-maps/{m.Map}/end", Json(new { endDate = "2031-01-01", rowVersion = m.MapVersion })),
            "POST /api/hrm/attendance/device-maps/{id:guid}/removal-done" => ($"/api/hrm/attendance/device-maps/{m.RemovalMap}/removal-done", Json(new { rowVersion = m.RemovalMapVersion })),
            "GET /api/hrm/attendance/unmapped" => ($"/api/hrm/attendance/unmapped?companyId={m.Org.Company}", null),
            "POST /api/hrm/attendance/unmapped/{id:guid}/discard" => ($"/api/hrm/attendance/unmapped/{m.Unmapped}/discard", Json(new { rowVersion = m.UnmappedVersion })),
            "GET /api/hrm/attendance/punch-log" => ($"/api/hrm/attendance/punch-log?companyId={m.Org.Company}", null),
            "POST /api/hrm/leave-types" => ("/api/hrm/leave-types", Json(new
            {
                companyId = m.Org.Company, code = "LT" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe leave", ur = "آزمائشی رخصت" }, isPaid = true,
                counting = "working_days", unit = "day", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
            })),
            "PUT /api/hrm/leave-types/{id:guid}" => ($"/api/hrm/leave-types/{m.LeaveType}", Json(new { requiresDocument = true, rowVersion = m.LeaveTypeVersion })),
            "POST /api/hrm/employments/{id:guid}/leave-ledger" => ($"/api/hrm/employments/{m.Employment}/leave-ledger", Json(new { leaveTypeId = m.LeaveType, kind = "grant", quantity = 1, entryDate = "2025-03-01", reason = "Probe grant" })),
            "POST /api/hrm/leave-ledger/{id:guid}/reverse" => ($"/api/hrm/leave-ledger/{m.LeaveEntry}/reverse", Json(new { reason = "Probe reversal" })),
            "GET /api/hrm/employments/{id:guid}/leave-balances" => ($"/api/hrm/employments/{m.Employment}/leave-balances?asOf=2024-06-30", null),
            "GET /api/hrm/my/leave-balances" => ("/api/hrm/my/leave-balances", null),
            "GET /api/hrm/employments/{id:guid}/leave-recompute" => ($"/api/hrm/employments/{m.Employment}/leave-recompute", null),
            // S1.32b: leave requests, the year-end's decisions and the leave side of a transfer.
            "POST /api/hrm/leave-requests/preview" => ("/api/hrm/leave-requests/preview", Json(new { employmentId = m.Employment, leaveTypeId = m.LeaveType, startDate = "2025-06-03" })),
            "POST /api/hrm/leave-requests" => ("/api/hrm/leave-requests", Json(new { employmentId = m.Employment, leaveTypeId = m.LeaveType, startDate = "2025-06-04", submit = false })),
            "PUT /api/hrm/leave-requests/{id:guid}/draft" => ($"/api/hrm/leave-requests/{m.LeaveDraft}/draft", Json(new { reason = "Probe change", rowVersion = m.LeaveDraftVersion })),
            "POST /api/hrm/leave-requests/{id:guid}/submit" => ($"/api/hrm/leave-requests/{m.LeaveDraft}/submit", Json(new { rowVersion = m.LeaveDraftVersion })),
            "POST /api/hrm/leave-requests/{id:guid}/cancel" => ($"/api/hrm/leave-requests/{m.LeaveApproved}/cancel", Json(new { reason = "Probe cancel" })),
            "POST /api/hrm/leave-requests/{id:guid}/change" => ($"/api/hrm/leave-requests/{m.LeaveApproved}/change", Json(new { startDate = "2025-07-07" })),
            "GET /api/hrm/leave-requests/{id:guid}/details" => ($"/api/hrm/leave-requests/{m.LeaveDraft}/details", null),
            "GET /api/hrm/leave-requests/{id:guid}/coverage" => ($"/api/hrm/leave-requests/{m.LeaveDraft}/coverage", null),
            "GET /api/hrm/leave-calendar" => ("/api/hrm/leave-calendar?from=2025-06-01&to=2025-06-30", null),
            "GET /api/hrm/leave/reports" => ("/api/hrm/leave/reports", null),
            "GET /api/hrm/leave/liability" => ($"/api/hrm/leave/liability?companyId={m.Org.Company}&leaveYear=2025", null),
            "GET /api/hrm/leave/reports/{code}" => ($"/api/hrm/leave/reports/balance_summary?companyId={m.Org.Company}&leaveYear=2025", null),
            "POST /api/hrm/leave-year-end-runs/{id:guid}/confirm" => ($"/api/hrm/leave-year-end-runs/{m.YearEndRun}/confirm", Json(new { reason = "Probe confirm" })),
            "POST /api/hrm/leave-year-end-runs/{id:guid}/rollback" => ($"/api/hrm/leave-year-end-runs/{m.YearEndRun}/rollback", Json(new { reason = "Probe roll back" })),
            "POST /api/hrm/leave-year-end-runs/prepare" => ("/api/hrm/leave-year-end-runs/prepare", Json(new { companyId = m.Org.Company, leaveYear = 2024 })), // CR-230
            "GET /api/hrm/leave-year-end-runs/preparations/{id:guid}" => ("/api/hrm/leave-year-end-runs/preparations/", null), // the run is started in RunAsync
            "POST /api/hrm/leave-postings" => ("/api/hrm/leave-postings", Json(new { companyId = m.Org.Company, kind = "expiry" })),
            "GET /api/hrm/leave-postings/{id:guid}" => ("/api/hrm/leave-postings/", null),
            "GET /api/hrm/employments/{id:guid}/leave-transfer" => ($"/api/hrm/employments/{m.Mover}/leave-transfer", null),
            "POST /api/hrm/employments/{id:guid}/leave-transfer" => ($"/api/hrm/employments/{m.Mover}/leave-transfer", Json(new { maps = new[] { new { fromLeaveTypeId = m.LeaveType, toLeaveTypeId = m.ToLeaveType } } })),
            "POST /api/hrm/employments/{id:guid}/attendance-days/process" => ($"/api/hrm/employments/{m.Employment}/attendance-days/process", Json(new { from = "2024-06-03", to = "2024-06-04" })),
            "GET /api/hrm/employments/{id:guid}/attendance-days" => ($"/api/hrm/employments/{m.Employment}/attendance-days?from=2024-06-01&to=2024-06-30", null),
            "GET /api/hrm/employments/{id:guid}/attendance-days/{date}/explain" => ($"/api/hrm/employments/{m.Employment}/attendance-days/2024-06-03/explain", null),
            "GET /api/hrm/attendance/exceptions" => ($"/api/hrm/attendance/exceptions?companyId={m.Org.Company}", null),
            "GET /api/hrm/attendance/dashboard" => ($"/api/hrm/attendance/dashboard?companyId={m.Org.Company}", null),
            "GET /api/hrm/attendance/dashboard/people" => ($"/api/hrm/attendance/dashboard/people?companyId={m.Org.Company}&status=present", null),
            "GET /api/hrm/attendance/dashboard/location-people" => ($"/api/hrm/attendance/dashboard/location-people?companyId={m.Org.Company}&flag=remote", null), // S1.64c
            "GET /api/hrm/attendance/reports" => ("/api/hrm/attendance/reports", null),
            "GET /api/hrm/attendance/reports/{code}" => ($"/api/hrm/attendance/reports/muster_daily?companyId={m.Org.Company}&from=2024-06-01&to=2024-06-30", null),
            "GET /api/hrm/report-catalogue" => ("/api/hrm/report-catalogue", null),
            "GET /api/hrm/hr-reports/{code}" => ($"/api/hrm/hr-reports/employee_master?companyId={m.Org.Company}", null),
            "GET /api/hrm/hr-dashboard" => ($"/api/hrm/hr-dashboard?companyId={m.Org.Company}", null),
            // S1.69c: the executive dashboard, one indicator drilled to departments and the definitions, each over every company of the caller's own customer (a company of A's named
            // by B is outside B's scope: 404, tested in ExecutiveDashboardTests).
            "GET /api/hrm/executive/dashboard" => ("/api/hrm/executive/dashboard", null),
            "GET /api/hrm/executive/indicators/{code}" => ("/api/hrm/executive/indicators/headcount?level=department", null),
            "GET /api/hrm/executive/definitions" => ("/api/hrm/executive/definitions", null),
            "POST /api/hrm/report-catalogue/{code}/clone" => ("/api/hrm/report-catalogue/hr.employee_master/clone", Json(new { name = "probe view " + Guid.NewGuid().ToString("N")[..8], columns = CloneColumns })), // S1.69d: a saved view of the caller's own
            "GET /api/hrm/mobile-reports/{code}" => ("/api/hrm/mobile-reports/devices", null), // S1.69d: counts of the caller's own customer only
            // S1.30a: requests for a date long past; the probe's company has no policy or lock, so a request that got through would be created.
            "POST /api/hrm/attendance/regularization-requests" => ("/api/hrm/attendance/regularization-requests", Json(new { employmentId = m.Employment, workDate = "2024-06-03", requestedIn = "2024-06-03T09:00:00+05:00", reason = "Probe correction" })),
            "POST /api/hrm/attendance/duty-requests" => ("/api/hrm/attendance/duty-requests", Json(new { employmentId = m.Employment, kind = "field_duty", startDate = "2024-06-03", endDate = "2024-06-04", purpose = "Probe duty" })),
            // S1.29b: A's worked-out overtime entry and applied warning penalty (written directly: the engine makes them), and overtime asked for a day in 2030
            // under the attendance policy of the material (pre-approval on working days).
            "POST /api/hrm/attendance/overtime-entries/{id:guid}/claim" => ($"/api/hrm/attendance/overtime-entries/{m.Overtime}/claim", Json(new { reason = "Probe claim" })),
            "POST /api/hrm/attendance/overtime-entries/{id:guid}/allow" => ($"/api/hrm/attendance/overtime-entries/{ProbeCard(m.Employment, "overtime")}/allow", Json(new { minutes = 30 })), // G10
            "POST /api/hrm/attendance/overtime-requests" => ("/api/hrm/attendance/overtime-requests", Json(new { employmentId = m.Employment, workDate = "2030-03-05", minutes = 60, reason = "Probe overtime" })),
            "GET /api/hrm/employments/{id:guid}/attendance-penalties/left" => ($"/api/hrm/employments/{m.Employment}/attendance-penalties/left?from=2024-06-01&to=2024-06-30", null),
            "POST /api/hrm/attendance/penalties/{id:guid}/waiver" => ($"/api/hrm/attendance/penalties/{m.Penalty}/waiver", Json(new { reason = "Probe waiver" })),
            // S1.31: the lock console on A's July pay period (open, past its cut-off) and August period (locked by a calculated run), an adjustment of an
            // August day and A's waiting adjustment (both written directly in the material, standing in for payroll's calculation).
            "GET /api/hrm/attendance/periods" => ($"/api/hrm/attendance/periods?companyId={m.Org.Company}", null),
            "GET /api/hrm/attendance/periods/{id:guid}" => ($"/api/hrm/attendance/periods/{m.Period}", null),
            "POST /api/hrm/attendance/periods/{id:guid}/lock-request" => ($"/api/hrm/attendance/periods/{m.Period}/lock-request", Json(new { reason = "Probe lock", acceptOpenItems = true })),
            "POST /api/hrm/attendance/periods/{id:guid}/reopen-request" => ($"/api/hrm/attendance/periods/{m.LockedPeriod}/reopen-request", Json(new { reason = "Probe reopen" })),
            "GET /api/hrm/attendance/periods/{id:guid}/late-events" => ($"/api/hrm/attendance/periods/{m.LockedPeriod}/late-events", null),
            "POST /api/hrm/attendance/adjustments/impact" => ("/api/hrm/attendance/adjustments/impact", Json(new { employmentId = m.LockedEmployment, kind = "attendance", days = new[] { new { date = Iso(m.LockedStart.AddDays(5)), result = "present" } } })),
            "POST /api/hrm/attendance/adjustments" => ("/api/hrm/attendance/adjustments", Json(new { employmentId = m.LockedEmployment, kind = "attendance", reason = "Probe adjustment", days = new[] { new { date = Iso(m.LockedStart.AddDays(11)), result = "present" } } })),
            "GET /api/hrm/attendance/adjustments" => ($"/api/hrm/attendance/adjustments?companyId={m.Org.Company}", null),
            // S1.35a: payroll runs (create, calculate with the lock first, summary, results), one-time inputs and the catalogue of formula inputs.
            "POST /api/hrm/pay-runs" => ("/api/hrm/pay-runs", Json(new { payGroupId = m.PayGroup, payPeriodId = m.FreePeriod })),
            "POST /api/hrm/pay-runs/{id:guid}/calculate" => ($"/api/hrm/pay-runs/{m.PayRun}/calculate", Json(new { acceptOpenItems = true })),
            "GET /api/hrm/pay-runs/{id:guid}/summary" => ($"/api/hrm/pay-runs/{m.PayRun}/summary", null),
            "GET /api/hrm/pay-runs/{id:guid}/results" => ($"/api/hrm/pay-runs/{m.PayRun}/results", null),
            // S1.35b: recalculation, cancel of a calculation and a result's trace (the other customer's run id is never found; the trace of an id that is
            // not one of this customer's results is not found either).
            "POST /api/hrm/pay-runs/{id:guid}/recalculate" => ($"/api/hrm/pay-runs/{m.PayRun}/recalculate", Json(new { acceptOpenItems = true })),
            "POST /api/hrm/pay-runs/{id:guid}/cancel-calculation" => ($"/api/hrm/pay-runs/{m.PayRun}/cancel-calculation", null),
            "GET /api/hrm/pay-results/{id:guid}/trace" => ($"/api/hrm/pay-results/{m.PayRun}/trace", null),
            "POST /api/hrm/pay/retro/preview" => ("/api/hrm/pay/retro/preview", Json(new { employmentId = m.LockedEmployment })),
            "POST /api/hrm/pay/whatif" => ("/api/hrm/pay/whatif", Json(new { runId = m.PayRun, changes = new[] { new { kind = "raise", percent = 5 } } })),
            // S1.38a: validation, the flags and their resolution, the variance report, review and the review document (the stage is set before, StageStates).
            "POST /api/hrm/pay-runs/{id:guid}/validate" => ($"/api/hrm/pay-runs/{m.PayRun}/validate", null),
            "GET /api/hrm/pay-runs/{id:guid}/flags" => ($"/api/hrm/pay-runs/{m.PayRun}/flags", null),
            "POST /api/hrm/pay-runs/{id:guid}/flags/resolve" => ($"/api/hrm/pay-runs/{m.PayRun}/flags/resolve", Json(new { action = "exclude", employmentIds = new[] { m.LockedEmployment }, reason = "Probe exclusion" })),
            "GET /api/hrm/pay-runs/{id:guid}/variance" => ($"/api/hrm/pay-runs/{m.PayRun}/variance", null),
            "POST /api/hrm/pay-runs/{id:guid}/review" => ($"/api/hrm/pay-runs/{m.PayRun}/review", Json(new { comment = "Probe review" })),
            "GET /api/hrm/pay-runs/{id:guid}/review" => ($"/api/hrm/pay-runs/{m.PayRun}/review", null),
            "POST /api/hrm/pay-runs/{id:guid}/lock" => ($"/api/hrm/pay-runs/{m.PayRun}/lock", null),
            "POST /api/hrm/pay-runs/{id:guid}/reopen" => ($"/api/hrm/pay-runs/{m.PayRun}/reopen", Json(new { reason = "Probe reopen" })),
            "POST /api/hrm/pay-runs/{id:guid}/close" => ($"/api/hrm/pay-runs/{m.PayRun}/close", null),
            // S1.40a: payment batches, bank files, status and failed payments; the ids of a batch and a line exist only once A's run is finalized (PaymentStageAsync replaces these).
            "POST /api/hrm/pay-runs/{id:guid}/payment-batches" => ($"/api/hrm/pay-runs/{m.PayRun}/payment-batches", Json(new { })),
            "GET /api/hrm/pay-runs/{id:guid}/payment-coverage" => ($"/api/hrm/pay-runs/{m.PayRun}/payment-coverage", null),
            "GET /api/hrm/payment-batch-views" => ("/api/hrm/payment-batch-views", null),
            "GET /api/hrm/payment-batches/{id:guid}/detail" => ($"/api/hrm/payment-batches/{Guid.NewGuid()}/detail", null),
            "POST /api/hrm/payment-batches/{id:guid}/validate" => ($"/api/hrm/payment-batches/{Guid.NewGuid()}/validate", null),
            "POST /api/hrm/payment-batches/{id:guid}/download" => ($"/api/hrm/payment-batches/{Guid.NewGuid()}/download", null),
            "POST /api/hrm/payment-batches/{id:guid}/cancel" => ($"/api/hrm/payment-batches/{Guid.NewGuid()}/cancel", Json(new { reason = "probe" })),
            "POST /api/hrm/payment-batches/{id:guid}/status-import" => ($"/api/hrm/payment-batches/{Guid.NewGuid()}/status-import", Json(new { content = "reference,status\n" })),
            "POST /api/hrm/payment-batches/{id:guid}/confirm" => ($"/api/hrm/payment-batches/{Guid.NewGuid()}/confirm", Json(new { valueDate = "2027-01-01", reference = "Probe statement", reason = "probe" })),
            "POST /api/hrm/payment-batches/{id:guid}/reissue" => ($"/api/hrm/payment-batches/{Guid.NewGuid()}/reissue", Json(new { })),
            "POST /api/hrm/payment-lines/{id:guid}/mark" => ($"/api/hrm/payment-lines/{Guid.NewGuid()}/mark", Json(new { status = "issued" })),
            "GET /api/hrm/payment-lines/{id:guid}/reveal" => ($"/api/hrm/payment-lines/{Guid.NewGuid()}/reveal", null),
            "GET /api/hrm/payment-failed-queue" => ("/api/hrm/payment-failed-queue", null),
            // S1.40b: payslips (make, a run's status, an employment's, one, its file, resend), the employee's own list and slip password, and the payroll reports; the payslip's id exists only once A's run is finalized (PayslipStageAsync replaces these).
            "POST /api/hrm/pay-runs/{id:guid}/payslips" => ($"/api/hrm/pay-runs/{m.PayRun}/payslips", Json(new { })),
            "GET /api/hrm/pay-runs/{id:guid}/payslips" => ($"/api/hrm/pay-runs/{m.PayRun}/payslips", null),
            "GET /api/hrm/employments/{id:guid}/payslips" => ($"/api/hrm/employments/{m.LockedEmployment}/payslips", null),
            "GET /api/hrm/payslips/{id:guid}" => ($"/api/hrm/payslips/{Guid.NewGuid()}", null),
            "GET /api/hrm/payslips/{id:guid}/file" => ($"/api/hrm/payslips/{Guid.NewGuid()}/file", null),
            "POST /api/hrm/payslips/{id:guid}/resend" => ($"/api/hrm/payslips/{Guid.NewGuid()}/resend", null),
            "GET /api/hrm/my/payslips" => ("/api/hrm/my/payslips", null),
            // S1.46b: returns and tax certificates (the ids exist only after the stage made a row; the lists and the employee's own list need none).
            "GET /api/hrm/compliance/returns" => ("/api/hrm/compliance/returns", null),
            "POST /api/hrm/compliance/returns/generate" => ("/api/hrm/compliance/returns/generate", Json(new { })),
            "GET /api/hrm/compliance/returns/{id:guid}" => ($"/api/hrm/compliance/returns/{Guid.NewGuid()}", null),
            "GET /api/hrm/compliance/returns/{id:guid}/file" => ($"/api/hrm/compliance/returns/{Guid.NewGuid()}/file", null),
            "GET /api/hrm/tax-certificates" => ("/api/hrm/tax-certificates", null),
            "POST /api/hrm/tax-certificates/generate" => ("/api/hrm/tax-certificates/generate", Json(new { })),
            "GET /api/hrm/tax-certificates/{id:guid}" => ($"/api/hrm/tax-certificates/{Guid.NewGuid()}", null),
            "GET /api/hrm/tax-certificates/{id:guid}/file" => ($"/api/hrm/tax-certificates/{Guid.NewGuid()}/file", null),
            "GET /api/hrm/my/tax-certificates" => ("/api/hrm/my/tax-certificates", null),
            "GET /api/hrm/my/payslip-password" => ("/api/hrm/my/payslip-password", null),
            "PUT /api/hrm/my/payslip-password" => ("/api/hrm/my/payslip-password", Json(new { password = "probe-probe-1" })),
            "GET /api/hrm/payroll-reports" => ("/api/hrm/payroll-reports", null),
            "GET /api/hrm/payroll-reports/{code}" => ($"/api/hrm/payroll-reports/register?runId={m.PayRun}", null),
            // S1.37a: a run's contribution summary (A's created run: no shares yet, the answer names the run) and who may be missing a registration in A's company.
            "GET /api/hrm/pay/contributions" => ($"/api/hrm/pay/contributions?run={m.PayRun}", null),
            "GET /api/hrm/pay/contributions/missing" => ($"/api/hrm/pay/contributions/missing?companyId={m.Org.Company}", null),
            // S1.37b: the gratuity A's employee has earned today (no gratuity policy in A's company: "rule missing", never zero).
            "GET /api/hrm/employments/{id:guid}/gratuity" => ($"/api/hrm/employments/{m.LockedEmployment}/gratuity", null),
            "POST /api/hrm/pay/contributions/preview" => ("/api/hrm/pay/contributions/preview", Json(new { runId = m.PayRun, versionIds = new[] { m.PayRun } })),
            "POST /api/hrm/pay-inputs" => ("/api/hrm/pay-inputs", Json(new { items = new[] { new { employmentId = m.LockedEmployment, payPeriodId = m.PayRunPeriod, componentId = m.OneTime, amount = 250m } } })),
            "GET /api/hrm/pay-inputs/waiting" => ($"/api/hrm/pay-inputs/waiting?payPeriodId={m.PayRunPeriod}", null), // G1 (R-3415)
            "POST /api/hrm/pay-inputs/waiting/{requestId:guid}/take-back" => ($"/api/hrm/pay-inputs/waiting/{m.WaitingInput}/take-back", null),
            "POST /api/hrm/pay-inputs/{id:guid}/cancel" => ($"/api/hrm/pay-inputs/{m.PayInput}/cancel", null),
            "POST /api/hrm/expense-claims" => ("/api/hrm/expense-claims", Json(new { employmentId = m.LockedEmployment, reimburseVia = "payment_batch", lines = new[] { ClaimLine(m) } })),
            "PUT /api/hrm/expense-claims/{id:guid}" => ($"/api/hrm/expense-claims/{m.Claim}", Json(new { reimburseVia = "payment_batch", rowVersion = m.ClaimVersion, lines = new[] { ClaimLine(m) } })),
            "POST /api/hrm/expense-claims/{id:guid}/submit" => ($"/api/hrm/expense-claims/{m.Claim}/submit", Json(new { rowVersion = m.ClaimVersion })),
            "POST /api/hrm/expense-claims/{id:guid}/cancel" => ($"/api/hrm/expense-claims/{m.Claim}/cancel", Json(new { rowVersion = m.ClaimVersion })),
            "GET /api/hrm/expense-claims/{id:guid}/detail" => ($"/api/hrm/expense-claims/{m.Claim}/detail", null),
            "POST /api/hrm/expense-claims/{id:guid}/line-decisions" => ($"/api/hrm/expense-claims/{m.WaitingClaim}/line-decisions", Json(new { decisions = new[] { new { lineId = m.WaitingLine, approvedAmount = 10m, reason = (string?)null } } })),
            "POST /api/hrm/expense-claims/{id:guid}/payment" => ($"/api/hrm/expense-claims/{ProbeCard(m.WaitingClaim, "claim-moved")}/payment", Json(new { way = "payment_run", reason = "Probe" })),
            "GET /api/hrm/employments/{id:guid}/open-expense-claims" => ($"/api/hrm/employments/{m.LockedEmployment}/open-expense-claims", null),
            "GET /api/hrm/expense-claims/new-context" => ("/api/hrm/expense-claims/new-context", null),
            // G29: names of the people of the rows on a page; a row of the other customer is simply not in the answer.
            "GET /api/hrm/expense-claims/people" => ($"/api/hrm/expense-claims/people?ids={m.WaitingClaim}", null),
            "GET /api/hrm/travel-requests/people" => ($"/api/hrm/travel-requests/people?ids={ProbeCard(m.WaitingClaim, "trip-paid")}", null),
            "GET /api/hrm/loans/people" => ($"/api/hrm/loans/people?ids={m.LoanActive}", null),
            "POST /api/hrm/travel-requests/{id:guid}/advance-write-off" => ($"/api/hrm/travel-requests/{ProbeCard(m.WaitingClaim, "trip-owed")}/advance-write-off", Json(new { reason = "Probe" })),
            // S1.49a: cycles (list, one, make, change, open, advance, close), participants (list, generate, add, leave out, put back), a person's cycles, goals (list, one, tree, make, change, cascade, submit, version, cancel) and progress (record, history).
            "GET /api/hrm/performance/cycles" => ("/api/hrm/performance/cycles", null),
            "GET /api/hrm/performance/cycles/{id:guid}" => ($"/api/hrm/performance/cycles/{m.Cycle}", null),
            "POST /api/hrm/performance/cycles" => ("/api/hrm/performance/cycles", Json(new { companyId = m.Org.Company, name = "Probe cycle", cycleType = "annual", periodStart = "2026-01-01", periodEnd = "2026-12-31", formId = m.AppraisalForm, eligibilityRule = new { conditions = Array.Empty<object>() }, phases = new { goal_setting = "2026-01-31", self_review = "2026-11-30", manager_review = "2026-12-10", calibration_input = "2026-12-15", sign_off = "2026-12-31" }, reviewTypes = SelfOnly })),
            "PUT /api/hrm/performance/cycles/{id:guid}" => ($"/api/hrm/performance/cycles/{m.DraftCycle}", Json(new { name = "Probe cycle renamed", rowVersion = m.DraftCycleVersion })),
            "POST /api/hrm/performance/cycles/{id:guid}/open" => ($"/api/hrm/performance/cycles/{m.DraftCycle}/open", null),
            "POST /api/hrm/performance/cycles/{id:guid}/advance" => ($"/api/hrm/performance/cycles/{m.Cycle}/advance", null),
            "POST /api/hrm/performance/cycles/{id:guid}/close" => ($"/api/hrm/performance/cycles/{m.Cycle}/close", null),
            "GET /api/hrm/performance/cycles/{id:guid}/participants" => ($"/api/hrm/performance/cycles/{m.Cycle}/participants", null),
            "POST /api/hrm/performance/cycles/{id:guid}/participants/generate" => ($"/api/hrm/performance/cycles/{m.Cycle}/participants/generate", Json(new { preview = true })),
            "POST /api/hrm/performance/cycles/{id:guid}/participants" => ($"/api/hrm/performance/cycles/{m.Cycle}/participants", Json(new { employmentId = m.LateEmployment, reason = "Probe" })),
            "POST /api/hrm/performance/participants/{id:guid}/exclude" => ($"/api/hrm/performance/participants/{m.Participant}/exclude", Json(new { reason = "Probe" })),
            "POST /api/hrm/performance/participants/{id:guid}/include" => ($"/api/hrm/performance/participants/{m.ExcludedParticipant}/include", Json(new { reason = "Probe" })),
            "GET /api/hrm/performance/my" => ("/api/hrm/performance/my", null),
            "GET /api/hrm/performance/goals" => ($"/api/hrm/performance/goals?cycleId={m.Cycle}", null),
            "GET /api/hrm/performance/goals/{id:guid}" => ($"/api/hrm/performance/goals/{m.Goal}", null),
            "GET /api/hrm/performance/cycles/{id:guid}/goal-tree" => ($"/api/hrm/performance/cycles/{m.Cycle}/goal-tree", null),
            "POST /api/hrm/performance/goals" => ("/api/hrm/performance/goals", Json(new { cycleId = m.Cycle, ownerEmploymentId = m.PerfEmployment, framework = "kpi", title = "Probe goal", weight = 0.2m, target = new { value = 10, unit = "u", direction = "higher" } })),
            "PUT /api/hrm/performance/goals/{id:guid}" => ($"/api/hrm/performance/goals/{m.Goal}", Json(new { title = "Probe goal renamed", rowVersion = m.GoalVersion })),
            "POST /api/hrm/performance/goals/{id:guid}/cascade" => ($"/api/hrm/performance/goals/{m.AgreedGoal}/cascade", Json(new { children = new[] { new { ownerEmploymentId = m.PerfEmployment, title = "Probe sub-goal", weight = 0.4m, target = new { value = 5, unit = "u", direction = "higher" } } } })),
            "POST /api/hrm/performance/goals/{id:guid}/submit" => ($"/api/hrm/performance/goals/{m.Goal}/submit", null),
            "POST /api/hrm/performance/goals/{id:guid}/versions" => ($"/api/hrm/performance/goals/{m.AgreedGoal}/versions", Json(new { title = "Probe version" })),
            "POST /api/hrm/performance/goals/{id:guid}/cancel" => ($"/api/hrm/performance/goals/{m.Goal}/cancel", null),
            "POST /api/hrm/performance/goals/{id:guid}/progress" => ($"/api/hrm/performance/goals/{m.AgreedGoal}/progress", Json(new { actual = 5 })),
            "GET /api/hrm/performance/goals/{id:guid}/progress" => ($"/api/hrm/performance/goals/{m.AgreedGoal}/progress", null),
            // S1.49b: reviews (the review cycle's material is the probe user's own: they are the reviewer of the pending peer review and the person of the signed-off one).
            "GET /api/hrm/performance/cycles/{id:guid}/reviews" => ($"/api/hrm/performance/cycles/{m.RvCycle}/reviews", null),
            "POST /api/hrm/performance/cycles/{id:guid}/assignments/generate" => ($"/api/hrm/performance/cycles/{m.RvCycle}/assignments/generate", null),
            "GET /api/hrm/performance/participants/{id:guid}/reviews" => ($"/api/hrm/performance/participants/{m.RvParticipant}/reviews", null),
            "POST /api/hrm/performance/participants/{id:guid}/assignments" => ($"/api/hrm/performance/participants/{m.RvParticipant}/assignments", Json(new { reviewType = "peer", reviewerEmploymentId = m.LateEmployment })),
            "POST /api/hrm/performance/assignments/{id:guid}/decide" => ($"/api/hrm/performance/assignments/{m.RvProposed}/decide", Json(new { approve = false, reason = "Probe" })),
            "POST /api/hrm/performance/assignments/{id:guid}/cancel" => ($"/api/hrm/performance/assignments/{m.RvCancel}/cancel", null),
            "POST /api/hrm/performance/participants/{id:guid}/assignments/stop" => ($"/api/hrm/performance/participants/{m.RvParticipant}/assignments/stop", Json(new { reviewType = "360" })),
            "GET /api/hrm/performance/my-reviews" => ("/api/hrm/performance/my-reviews", null),
            "GET /api/hrm/performance/assignments/{id:guid}/form" => ($"/api/hrm/performance/assignments/{m.RvRater}/form", null),
            "PUT /api/hrm/performance/assignments/{id:guid}/answers" => ($"/api/hrm/performance/assignments/{m.RvRater}/answers", Json(new { answers = new { note = "Probe" }, rowVersion = 1 })),
            "POST /api/hrm/performance/assignments/{id:guid}/submit" => ($"/api/hrm/performance/assignments/{m.RvRater}/submit", null),
            "POST /api/hrm/performance/assignments/{id:guid}/decline" => ($"/api/hrm/performance/assignments/{m.RvRater}/decline", Json(new { reason = "Probe" })),
            "GET /api/hrm/performance/participants/{id:guid}/results" => ($"/api/hrm/performance/participants/{m.RvSignParticipant}/results", null),
            "POST /api/hrm/performance/participants/{id:guid}/signoff-request" => ($"/api/hrm/performance/participants/{m.RvSignParticipant}/signoff-request", null),
            "POST /api/hrm/performance/participants/{id:guid}/acknowledge" => ($"/api/hrm/performance/participants/{m.RvSigned}/acknowledge", Json(new { comment = "Probe" })),
            "PUT /api/hrm/performance/cycles/{id:guid}/outcome-rules" => ($"/api/hrm/performance/cycles/{m.RvCycle}/outcome-rules", Json(new { rules = Array.Empty<object>() })),
            "GET /api/hrm/performance/cycles/{id:guid}/outcomes" => ($"/api/hrm/performance/cycles/{m.RvCycle}/outcomes", null),
            // S1.50a: the catalogue and sessions (reads, schedule, open, change, cancel, results), the enrolment check, request and withdrawal, a person's and the team's learning, the records.
            // S1.50b: required-training rules (read, make, change, switch off, apply), requirements (read, waive), certifications and the three reports.
            "GET /api/hrm/learning/training-rules" => ("/api/hrm/learning/training-rules", null),
            "POST /api/hrm/learning/training-rules" => ("/api/hrm/learning/training-rules", Json(new { companyId = m.Org.Company, courseId = m.Course, appliesRule = UnitRule(m.Org.OrgUnit), dueWithinDays = 30 })),
            "PUT /api/hrm/learning/training-rules/{id:guid}" => ($"/api/hrm/learning/training-rules/{m.TrainingRule}", Json(new { appliesRule = UnitRule(m.Org.OrgUnit), dueWithinDays = 45, rowVersion = m.TrainingRuleVersion })),
            "POST /api/hrm/learning/training-rules/{id:guid}/deactivate" => ($"/api/hrm/learning/training-rules/{m.TrainingRuleOff}/deactivate", null),
            "POST /api/hrm/learning/training-rules/{id:guid}/apply" => ($"/api/hrm/learning/training-rules/{m.TrainingRule}/apply", null),
            "GET /api/hrm/learning/requirements" => ($"/api/hrm/learning/requirements?ruleId={m.TrainingRule}", null),
            "GET /api/hrm/learning/my/requirements" => ($"/api/hrm/learning/my/requirements?employmentId={m.LockedEmployment}", null),
            "POST /api/hrm/learning/requirements/{id:guid}/waive" => ($"/api/hrm/learning/requirements/{m.TrainingWaive}/waive", Json(new { reason = "probe" })),
            "GET /api/hrm/learning/certifications" => ("/api/hrm/learning/certifications", null),
            "GET /api/hrm/learning/my/certifications" => ($"/api/hrm/learning/my/certifications?employmentId={m.LockedEmployment}", null),
            "GET /api/hrm/learning/reports/hours-cost" => ("/api/hrm/learning/reports/hours-cost", null),
            "GET /api/hrm/learning/reports/compliance" => ("/api/hrm/learning/reports/compliance", null),
            "GET /api/hrm/learning/reports/expiring" => ("/api/hrm/learning/reports/expiring", null),
            // S1.50b item 7: bonds (enter one, what leaving would recover, ask for a waiver).
            "GET /api/hrm/learning/bonds" => ($"/api/hrm/learning/bonds?employmentId={m.Unlinked}", null),
            "POST /api/hrm/learning/bonds" => ("/api/hrm/learning/bonds", Json(new { employmentId = m.Unlinked, amount = 100m, currencyCode = "TST", obligationFrom = "2030-01-01", obligationUntil = "2030-12-31", recoveryRule = "full" })),
            "GET /api/hrm/learning/bonds/{id:guid}/recovery" => ($"/api/hrm/learning/bonds/{m.BondRead}/recovery?lastWorkingDay=2030-06-30", null),
            "POST /api/hrm/learning/bonds/{id:guid}/waiver-request" => ($"/api/hrm/learning/bonds/{m.BondWaive}/waiver-request", Json(new { reason = "probe" })),
            "GET /api/hrm/learning/catalogue" => ("/api/hrm/learning/catalogue", null),
            "GET /api/hrm/learning/sessions" => ("/api/hrm/learning/sessions", null),
            "GET /api/hrm/learning/sessions/{id:guid}" => ($"/api/hrm/learning/sessions/{m.Session}", null),
            "POST /api/hrm/learning/sessions" => ("/api/hrm/learning/sessions", Json(new { courseId = m.Course, startAt = DateTimeOffset.UtcNow.AddDays(20), endAt = DateTimeOffset.UtcNow.AddDays(20).AddHours(4), capacity = 5 })),
            "PUT /api/hrm/learning/sessions/{id:guid}" => ($"/api/hrm/learning/sessions/{m.Session}", Json(new { startAt = DateTimeOffset.UtcNow.AddDays(21), endAt = DateTimeOffset.UtcNow.AddDays(21).AddHours(4), capacity = 6 })),
            "POST /api/hrm/learning/sessions/{id:guid}/open" => ($"/api/hrm/learning/sessions/{m.PlannedSession}/open", null),
            "POST /api/hrm/learning/sessions/{id:guid}/cancel" => ($"/api/hrm/learning/sessions/{m.PlannedSession}/cancel", Json(new { reason = "probe" })),
            "POST /api/hrm/learning/sessions/{id:guid}/results" => ($"/api/hrm/learning/sessions/{m.HeldSession}/results", Json(new { results = new[] { new { enrolmentId = m.HeldEnrolment, outcome = "passed" } } })),
            "GET /api/hrm/learning/sessions/{id:guid}/enrolment-check" => ($"/api/hrm/learning/sessions/{m.Session}/enrolment-check?employmentId={m.LockedEmployment}", null),
            "POST /api/hrm/learning/enrolments" => ("/api/hrm/learning/enrolments", Json(new { sessionId = m.Session, employmentId = m.Employment })),
            "POST /api/hrm/learning/enrolments/{id:guid}/withdraw" => ($"/api/hrm/learning/enrolments/{m.Enrolment}/withdraw", null),
            "POST /api/hrm/learning/enrolments/{id:guid}/feedback" => ($"/api/hrm/learning/enrolments/{ProbeOwnSeat(m.Punching)}/feedback", Json(new { rating = 4 })),
            "GET /api/hrm/learning/my" => ($"/api/hrm/learning/my?employmentId={m.LockedEmployment}", null),
            "GET /api/hrm/learning/team" => ("/api/hrm/learning/team", null),
            "POST /api/hrm/learning/records" => ("/api/hrm/learning/records", Json(new { employmentId = m.LockedEmployment, title = "Probe learning", completedOn = Iso(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)) })),
            "POST /api/hrm/learning/records/{id:guid}/correct" => ($"/api/hrm/learning/records/{m.LearningRecord}/correct", Json(new { title = "Probe learning corrected", completedOn = Iso(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)), outcome = "passed" })),
            // S1.41: loan types, the application and its preview, the detail, cancel, payout, repayment and the two reports.
            // Gap part G2 (R-3255, R-3256): the choices a form offers by name, for A's company, and the colleague lookup of feedback.
            "GET /api/hrm/loan-types/choices" => ($"/api/hrm/loan-types/choices?companyId={m.Org.Company}", null),
            "GET /api/hrm/expense-categories/choices" => ($"/api/hrm/expense-categories/choices?companyId={m.Org.Company}", null),
            "GET /api/hrm/pay-groups/bank-accounts" => ($"/api/hrm/pay-groups/bank-accounts?companyId={m.Org.Company}", null),
            "GET /api/hrm/pay/tax/rules" => ("/api/hrm/pay/tax/rules", null),
            "GET /api/hrm/feedback/colleagues" => ("/api/hrm/feedback/colleagues?search=Probe", null),
            "POST /api/hrm/loan-types" => ("/api/hrm/loan-types", Json(new { companyId = m.Org.Company, code = "LT" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe type" }, kind = "advance", policyId = m.LoanPolicy, deductionComponentId = m.LoanDeduction })),
            "PUT /api/hrm/loan-types/{id:guid}" => ($"/api/hrm/loan-types/{m.LoanType}", Json(new { rowVersion = m.LoanTypeVersion, isActive = true })),
            "POST /api/hrm/loans/preview" => ("/api/hrm/loans/preview", Json(new { employmentId = m.LoanEmployment, loanTypeId = m.LoanType, principal = 1000m, installments = 2 })),
            "POST /api/hrm/loans" => ("/api/hrm/loans", Json(new { employmentId = m.LoanEmployment, loanTypeId = m.LoanType, principal = 1000m, installments = 2, reason = "Probe" })),
            "GET /api/hrm/loans/{id:guid}/detail" => ($"/api/hrm/loans/{m.LoanApproved}/detail", null),
            "POST /api/hrm/loans/{id:guid}/cancel" => ($"/api/hrm/loans/{m.LoanApproved}/cancel", null),
            // S1.75c: a loan change request names A's loan; HR's adjustment names A's loan and an installment that does not exist (the other customer must see no difference).
            "POST /api/hrm/card-statements" => ("/api/hrm/card-statements", Json(new { companyId = m.Org.Company, statementRef = "PS-" + Guid.NewGuid().ToString("N")[..10], currencyCode = m.ClaimCurrency, paidBy = "company", lines = new[] { new { date = "2025-01-02", amount = 1m } } })),
            "POST /api/hrm/card-statements/read-file" => ("/api/hrm/card-statements/read-file", Json(new { csv = "Date,Amount\n2025-01-02,1\n" })),
            "POST /api/hrm/travel-requests" => ("/api/hrm/travel-requests", Json(ProbeTrip(m.Unlinked))),
            "PUT /api/hrm/travel-requests/{id:guid}/draft" => ($"/api/hrm/travel-requests/{ProbeCard(m.WaitingClaim, "trip-draft")}/draft", Json(ProbeTrip(null))),
            "POST /api/hrm/travel-requests/{id:guid}/submit" => ($"/api/hrm/travel-requests/{ProbeCard(m.WaitingClaim, "trip-submit")}/submit", Json(new { })),
            "POST /api/hrm/travel-requests/{id:guid}/cancel" => ($"/api/hrm/travel-requests/{ProbeCard(m.WaitingClaim, "trip-cancel")}/cancel", Json(new { })),
            "GET /api/hrm/travel-requests/{id:guid}/details" => ($"/api/hrm/travel-requests/{ProbeCard(m.WaitingClaim, "trip-draft")}/details", null),
            "POST /api/hrm/travel-requests/{id:guid}/advance-decision" => ($"/api/hrm/travel-requests/{ProbeCard(m.WaitingClaim, "trip-waiting")}/advance-decision", Json(new { amount = 1m })),
            "POST /api/hrm/travel-requests/{id:guid}/advance-entries" => ($"/api/hrm/travel-requests/{ProbeCard(m.WaitingClaim, "trip-paid")}/advance-entries", Json(new { kind = "paid", amount = 1m, date = "2025-01-02", reference = "PROBE" })),
            "POST /api/hrm/travel-requests/{id:guid}/close" => ($"/api/hrm/travel-requests/{ProbeCard(m.WaitingClaim, "trip-close")}/close", Json(new { })),
            "GET /api/hrm/loan-reports/benefit-facts" => ($"/api/hrm/loan-reports/benefit-facts?companyId={m.Org.Company}&from=2025-01-01&to=2025-06-30", null),
            "GET /api/hrm/card-statements/{id:guid}/lines" => ($"/api/hrm/card-statements/{ProbeCard(m.WaitingClaim, "stmt")}/lines", null),
            "POST /api/hrm/card-statements/{id:guid}/rematch" => ($"/api/hrm/card-statements/{ProbeCard(m.WaitingClaim, "empty")}/rematch", Json(new { })),
            "GET /api/hrm/card-statement-lines/{id:guid}/candidates" => ($"/api/hrm/card-statement-lines/{ProbeCard(m.WaitingClaim, "ignore")}/candidates", null),
            "POST /api/hrm/card-statement-lines/{id:guid}/match" => ($"/api/hrm/card-statement-lines/{ProbeCard(m.WaitingClaim, "match")}/match", Json(new { claimLineId = m.WaitingLine })),
            "POST /api/hrm/card-statement-lines/{id:guid}/unmatch" => ($"/api/hrm/card-statement-lines/{ProbeCard(m.WaitingClaim, "unmatch")}/unmatch", Json(new { })),
            "POST /api/hrm/card-statement-lines/{id:guid}/ignore" => ($"/api/hrm/card-statement-lines/{ProbeCard(m.WaitingClaim, "ignore")}/ignore", Json(new { reason = "Probe" })),
            "POST /api/hrm/loan-change-requests" => ("/api/hrm/loan-change-requests", Json(new { loanId = ProbeOwnLoan(m.Punching), kind = "skip", skipCount = 1, reason = "Probe" })),
            "POST /api/hrm/loans/{id:guid}/installments/{installmentId:guid}/adjust" => ($"/api/hrm/loans/{m.LoanActive}/installments/{ProbeInstallment(m.LoanActive)}/adjust", Json(new { action = "hold", reason = "Probe" })),
            "POST /api/hrm/loans/{id:guid}/disburse" => ($"/api/hrm/loans/{m.LoanApproved}/disburse", Json(new { date = "2025-01-02", reference = "PROBE-REF" })),
            // S1.24a: the document vault. The entries are written directly (handing in needs a file); each mutating action has an entry of its own.
            "GET /api/hrm/documents" => ($"/api/hrm/documents?employmentId={m.Employment}", null),
            "GET /api/hrm/documents/{id:guid}" => ($"/api/hrm/documents/{m.DocRead}", null),
            "POST /api/hrm/documents" => ("/api/hrm/documents", Json(new { employmentId = m.Employment, documentType = "degree" })),
            "POST /api/hrm/documents/{id:guid}/submit" => ($"/api/hrm/documents/{m.DocSubmit}/submit", Json(new { rowVersion = 1, expiryDate = "2030-01-01" })),
            "POST /api/hrm/documents/{id:guid}/verify" => ($"/api/hrm/documents/{m.DocVerify}/verify", Json(new { rowVersion = 1 })),
            "POST /api/hrm/documents/{id:guid}/reject" => ($"/api/hrm/documents/{m.DocReject}/reject", Json(new { reason = "Probe reason", rowVersion = 1 })),
            "DELETE /api/hrm/documents/{id:guid}" => ($"/api/hrm/documents/{m.DocRemove}", null),
            "POST /api/hrm/document-requests" => ("/api/hrm/document-requests", Json(new { employmentIds = new[] { m.Employment }, documentType = "degree", dueDate = "2035-01-01", note = "Probe" })),
            "GET /api/hrm/document-types" => ("/api/hrm/document-types", null),
            "POST /api/hrm/document-types" => ("/api/hrm/document-types", Json(new { code = "probe" + Guid.NewGuid().ToString("N")[..10], labelEn = "Probe type" })),
            "PUT /api/hrm/document-types/{code}" => ($"/api/hrm/document-types/{m.DocType}", Json(new { hrOnly = false, rowVersion = m.DocTypeVersion })),
            // S1.24b: letters (reads, a draft, a proposal for an event, a self-service request, submit, issue, cancel, acknowledge) and letter types.
            "GET /api/hrm/letters" => ($"/api/hrm/letters?employmentId={m.Employment}", null),
            "GET /api/hrm/letters/{id:guid}" => ($"/api/hrm/letters/{m.LetterRead}", null),
            "GET /api/hrm/letters/{id:guid}/preview" => ($"/api/hrm/letters/{m.LetterRead}/preview", null),
            "POST /api/hrm/letters" => ("/api/hrm/letters", Json(new { employmentId = m.Employment, letterType = "experience" })),
            "POST /api/hrm/letters/from-event/{eventId:guid}" => ($"/api/hrm/letters/from-event/{m.LetterEvent}", Json(new { language = "en" })),
            "POST /api/hrm/letters/requests" => ("/api/hrm/letters/requests", Json(new { letterType = "experience" })),
            // S1.26a: the employee portal (the probe's token user is linked to its own employment), HR's queue of service requests.
            "GET /api/hrm/me/employments" => ("/api/hrm/me/employments", null),
            "GET /api/hrm/me/profile" => ("/api/hrm/me/profile", null),
            "GET /api/hrm/me/home" => ("/api/hrm/me/home", null),
            // G14: the person's own birthdays list and date display (the token user's own; none of A's ids in the path); the resubmit's target is made above.
            "GET /api/hrm/me/birthdays" => ("/api/hrm/me/birthdays", null),
            "GET /api/hrm/me/date-display" => ("/api/hrm/me/date-display", null),
            "PUT /api/hrm/me/change-requests/{id:guid}" => (endpoint.Pattern, null),
            "GET /api/hrm/me/search" => ("/api/hrm/me/search?q=Probe", null),
            // S1.68c: the phone's profile summary and the person's own payment accounts (the token user's own; the reveal names A's account, which B's token must not reach).
            "GET /api/hrm/me/profile/summary" => ("/api/hrm/me/profile/summary", null),
            "GET /api/hrm/me/bank-accounts" => ("/api/hrm/me/bank-accounts", null),
            "GET /api/hrm/me/bank-accounts/{id:guid}/reveal" => ($"/api/hrm/me/bank-accounts/{m.OwnAccount}/reveal", null),
            // G4: the token user's own request (none of A's ids in it) and the withdrawal of one made just before.
            "POST /api/hrm/me/bank-accounts/requests" => ("/api/hrm/me/bank-accounts/requests", OwnBankRequest),
            "POST /api/hrm/me/bank-accounts/requests/{id:guid}/withdraw" => ($"/api/hrm/me/bank-accounts/requests/{Guid.Empty}/withdraw", null),
            // S1.68a: the person's own attendance month and day (the token user's own; none of A's ids in the path).
            // The suite calls the same path as B's own control call, so no id of A is named (review S1.68 L6: naming A's employment would refuse B's own call by design).
            "GET /api/hrm/me/attendance/month" => ("/api/hrm/me/attendance/month", null),
            "GET /api/hrm/me/attendance/days/{date}" => ($"/api/hrm/me/attendance/days/{Iso(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1))}", null),
            // S1.68b: the person's own leave summary and history (the token user's own; none of A's ids in the path).
            "GET /api/hrm/me/leave/summary" => ("/api/hrm/me/leave/summary", null),
            "GET /api/hrm/me/leave/requests" => ("/api/hrm/me/leave/requests", null),
            // S1.68d: the person's own pay summary for the phone (the token user's own; none of A's ids in the path, as the attendance and leave reads above).
            "GET /api/hrm/me/pay/summary" => ("/api/hrm/me/pay/summary", null),
            "GET /api/hrm/me/change-rules" => ("/api/hrm/me/change-rules", null),
            "GET /api/hrm/me/change-requests" => ("/api/hrm/me/change-requests", null),
            "POST /api/hrm/me/change-requests" => ("/api/hrm/me/change-requests", Json(new { kind = "contact", proposed = new { kind = "mobile", value = "0300" + Guid.NewGuid().ToString("N")[..7] } })),
            "GET /api/hrm/me/service-kinds" => ("/api/hrm/me/service-kinds", null),
            // S1.26b: the manager portal (team list, calendar, requests, requests made for a team member), the workspaces and client availability.
            "GET /api/hrm/me/functions" => ("/api/hrm/me/functions", null),
            "GET /api/hrm/team/members" => ("/api/hrm/team/members", null),
            "GET /api/hrm/team/calendar" => ("/api/hrm/team/calendar", null),
            "GET /api/hrm/team/today" => ("/api/hrm/team/today", null), // S1.69a
            "GET /api/hrm/team/requests" => ("/api/hrm/team/requests", null),
            "GET /api/hrm/team/service-kinds" => ("/api/hrm/team/service-kinds", null),
            "GET /api/hrm/team/{employmentId:guid}/change-rules" => ($"/api/hrm/team/{m.LoanEmployment}/change-rules", null),
            "POST /api/hrm/team/{employmentId:guid}/change-requests" => ($"/api/hrm/team/{m.LoanEmployment}/change-requests", Json(new { kind = "contact", proposed = new { kind = "mobile", value = "0311" + Guid.NewGuid().ToString("N")[..7] } })),
            "POST /api/hrm/team/{employmentId:guid}/service-requests" => ($"/api/hrm/team/{m.LoanEmployment}/service-requests", Json(new { kind = "other", note = "Probe" })),
            "GET /api/hrm/workspaces/{workspace}" => ("/api/hrm/workspaces/hr", null),
            "GET /api/hrm/workspaces/hr/workforce" => ("/api/hrm/workspaces/hr/workforce", null), // S1.69b
            // S1.46a: obligations, tasks (list, summary, file with proof, not applicable, give to a person), register templates and the generic register run.
            "GET /api/hrm/compliance/obligations" => ("/api/hrm/compliance/obligations", null),
            "GET /api/hrm/compliance/obligations/{id:guid}" => ($"/api/hrm/compliance/obligations/{m.CplObligation}", null),
            "POST /api/hrm/compliance/obligations" => ("/api/hrm/compliance/obligations", Json(CplObligationBody(m, "CPL" + Guid.NewGuid().ToString("N")[..8], null))),
            "PUT /api/hrm/compliance/obligations/{id:guid}" => ($"/api/hrm/compliance/obligations/{m.CplObligation}", Json(CplObligationBody(m, null, m.CplObligationVersion))),
            "DELETE /api/hrm/compliance/obligations/{id:guid}" => ($"/api/hrm/compliance/obligations/{m.CplRetire}", null),
            "POST /api/hrm/compliance/obligations/{id:guid}/generate" => ($"/api/hrm/compliance/obligations/{m.CplObligation}/generate", null),
            "GET /api/hrm/compliance/tasks" => ("/api/hrm/compliance/tasks", null),
            "GET /api/hrm/compliance/summary" => ("/api/hrm/compliance/summary", null),
            "GET /api/hrm/compliance/risk" => ("/api/hrm/compliance/risk", null),
            "POST /api/hrm/compliance/tasks/{id:guid}/file" => ($"/api/hrm/compliance/tasks/{m.CplFile}/file", Json(new { fileId = m.CplFileProof, note = "Probe filing", rowVersion = m.CplFileVersion })),
            "POST /api/hrm/compliance/tasks/{id:guid}/not-applicable" => ($"/api/hrm/compliance/tasks/{m.CplNa}/not-applicable", Json(new { reason = "Probe: does not apply", rowVersion = m.CplNaVersion })),
            "POST /api/hrm/compliance/tasks/{id:guid}/assign" => ($"/api/hrm/compliance/tasks/{m.CplAssign}/assign", Json(new { ownerUserId = (Guid?)null, rowVersion = m.CplAssignVersion })),
            "GET /api/hrm/compliance/templates" => ("/api/hrm/compliance/templates", null),
            "GET /api/hrm/compliance/template-objects" => ("/api/hrm/compliance/template-objects", null), // R-582
            "GET /api/hrm/compliance/templates/{id:guid}" => ($"/api/hrm/compliance/templates/{m.CplTemplate}", null),
            "POST /api/hrm/compliance/templates" => ("/api/hrm/compliance/templates", Json(CplTemplateBody(m, "CPL" + Guid.NewGuid().ToString("N")[..8], null))),
            "PUT /api/hrm/compliance/templates/{id:guid}" => ($"/api/hrm/compliance/templates/{m.CplTemplate}", Json(CplTemplateBody(m, null, m.CplTemplateVersion))),
            "DELETE /api/hrm/compliance/templates/{id:guid}" => ($"/api/hrm/compliance/templates/{m.CplTemplateRetire}", null),
            "GET /api/hrm/compliance/registers/catalogue" => ("/api/hrm/compliance/registers/catalogue", null),
            "GET /api/hrm/compliance/registers/{templateId:guid}/run" => ($"/api/hrm/compliance/registers/{m.CplTemplate}/run?from=2025-01-01&to=2025-01-31", null),
            "GET /api/hrm/me/service-requests" => ("/api/hrm/me/service-requests", null),
            "POST /api/hrm/me/service-requests" => ("/api/hrm/me/service-requests", Json(new { kind = "other", note = "Probe request" })),
            "POST /api/hrm/me/service-requests/{id:guid}/cancel" => ($"/api/hrm/me/service-requests/{m.SvcCancel}/cancel", null),
            "GET /api/hrm/service-requests/queue" => ("/api/hrm/service-requests/queue", null),
            "POST /api/hrm/service-requests/{id:guid}/status" => ($"/api/hrm/service-requests/{m.SvcHandle}/status", Json(new { status = "in_progress", rowVersion = 1 })),
            "PUT /api/hrm/letters/{id:guid}/text" => ($"/api/hrm/letters/{m.LetterWords}/text", Json(new { text = "", rowVersion = 1 })), // G9: the maker's own words; the letter's template prints them, taking them away asks no template
            "POST /api/hrm/letters/{id:guid}/submit" => ($"/api/hrm/letters/{m.LetterSubmit}/submit", Json(new { rowVersion = 1 })),
            "POST /api/hrm/letters/{id:guid}/issue" => ($"/api/hrm/letters/{m.LetterIssue}/issue", Json(new { rowVersion = 1 })),
            "POST /api/hrm/letters/{id:guid}/cancel" => ($"/api/hrm/letters/{m.LetterCancel}/cancel", Json(new { reason = "Probe", reissue = false, rowVersion = 1 })),
            "POST /api/hrm/letters/{id:guid}/acknowledge" => ($"/api/hrm/letters/{m.LetterAck}/acknowledge", Json(new { rowVersion = 1 })),
            // S1.24c: policy publications (list, mine, detail, report, make, change, new version, publish, withdraw, acknowledge).
            "GET /api/hrm/policy-publications" => ($"/api/hrm/policy-publications?companyId={m.Org.Company}", null),
            "GET /api/hrm/policy-publications/mine" => ("/api/hrm/policy-publications/mine", null),
            "GET /api/hrm/policy-publications/{id:guid}" => ($"/api/hrm/policy-publications/{m.PubRead}", null),
            "GET /api/hrm/policy-publications/{id:guid}/report" => ($"/api/hrm/policy-publications/{m.PubRead}/report", null),
            "POST /api/hrm/policy-publications" => ("/api/hrm/policy-publications", Json(new { companyId = m.Org.Company, policyCode = "probe-new-" + Guid.NewGuid().ToString("N")[..10], title = new { en = "Probe" } })),
            "PUT /api/hrm/policy-publications/{id:guid}" => ($"/api/hrm/policy-publications/{m.PubUpdate}", Json(new { title = new { en = "Probe changed" }, rowVersion = 1 })),
            "POST /api/hrm/policy-publications/{id:guid}/new-version" => ($"/api/hrm/policy-publications/{m.PubNewVersion}/new-version", null),
            "POST /api/hrm/policy-publications/{id:guid}/publish" => ($"/api/hrm/policy-publications/{m.PubPublish}/publish", Json(new { rowVersion = 1 })),
            "POST /api/hrm/policy-publications/{id:guid}/withdraw" => ($"/api/hrm/policy-publications/{m.PubWithdraw}/withdraw", Json(new { reason = "Probe", rowVersion = 1 })),
            "POST /api/hrm/policy-publications/{id:guid}/acknowledge" => ($"/api/hrm/policy-publications/{m.PubAck}/acknowledge", null),
            "GET /api/hrm/letter-types" => ("/api/hrm/letter-types", null),
            "POST /api/hrm/letter-types" => ("/api/hrm/letter-types", Json(new { code = "probe" + Guid.NewGuid().ToString("N")[..10], label = new { en = "Probe type" } })),
            "PUT /api/hrm/letter-types/{code}" => ($"/api/hrm/letter-types/{m.LetterType}", Json(new { needsApproval = false, rowVersion = m.LetterTypeVersion })),
            // S1.25a: checklist templates, the HR overview, an employment's checklists, starting and cancelling one, the task list and its four actions.
            "GET /api/hrm/checklist-setup/templates" => ("/api/hrm/checklist-setup/templates", null),
            "GET /api/hrm/checklist-setup/templates/{id:guid}" => ($"/api/hrm/checklist-setup/templates/{m.CkTemplate}", null),
            "POST /api/hrm/checklist-setup/templates" => ("/api/hrm/checklist-setup/templates", Json(CkTemplateBody(m, "CK" + Guid.NewGuid().ToString("N")[..8], null))),
            "PUT /api/hrm/checklist-setup/templates/{id:guid}" => ($"/api/hrm/checklist-setup/templates/{m.CkTemplate}", Json(CkTemplateBody(m, null, m.CkTemplateVersion))),
            "DELETE /api/hrm/checklist-setup/templates/{id:guid}" => ($"/api/hrm/checklist-setup/templates/{m.CkRetire}", null),
            "GET /api/hrm/onboarding/checklists" => ("/api/hrm/onboarding/checklists", null),
            "GET /api/hrm/employments/{id:guid}/checklists" => ($"/api/hrm/employments/{m.CkEmployment}/checklists", null),
            "POST /api/hrm/employments/{id:guid}/checklists" => ($"/api/hrm/employments/{m.Employment}/checklists", Json(new { templateId = m.CkTemplate })),
            "POST /api/hrm/checklists/{id:guid}/cancel" => ($"/api/hrm/checklists/{m.CkCancel}/cancel", Json(new { })),
            "GET /api/hrm/checklist-tasks" => ("/api/hrm/checklist-tasks", null),
            "POST /api/hrm/checklist-tasks/{id:guid}/claim" => ($"/api/hrm/checklist-tasks/{m.CkClaim}/claim", Json(new { })),
            "POST /api/hrm/checklist-tasks/{id:guid}/done" => ($"/api/hrm/checklist-tasks/{m.CkDone}/done", Json(new { })),
            "POST /api/hrm/checklist-tasks/{id:guid}/not-applicable" => ($"/api/hrm/checklist-tasks/{m.CkNa}/not-applicable", Json(new { note = "Probe: does not apply" })),
            "POST /api/hrm/checklist-tasks/{id:guid}/waive" => ($"/api/hrm/checklist-tasks/{m.CkWaive}/waive", Json(new { note = "Probe: waived by HR" })),
            // S1.73b: the buddy of a new hire (read, name, end), the buddy's own list, the pre-boarding page and starting the form of an item (the probe's item asks for none: the domain refusal shows the route reaches A's own item).
            "GET /api/hrm/employments/{id:guid}/buddies" => ($"/api/hrm/employments/{m.CkEmployment}/buddies", null),
            "POST /api/hrm/employments/{id:guid}/buddies" => ($"/api/hrm/employments/{m.Employment}/buddies", Json(new { buddyEmploymentId = m.Unlinked })),
            "POST /api/hrm/employments/{id:guid}/buddies/end" => ($"/api/hrm/employments/{m.Unlinked}/buddies/end", Json(new { reason = "Probe" })),
            "GET /api/hrm/my/buddy-of" => ("/api/hrm/my/buddy-of", null),
            "GET /api/hrm/me/preboarding" => ("/api/hrm/me/preboarding", null),
            "POST /api/hrm/checklist-tasks/{id:guid}/start-form" => ($"/api/hrm/checklist-tasks/{m.CkClaim}/start-form", null),
            // S1.25b: separations (catalogue, own status, list, alumni, one, clearance of an employment, record an exit, withdraw an accepted one, exit data, a proposed letter) and the probation outcome.
            "GET /api/hrm/separation-catalogue" => ("/api/hrm/separation-catalogue", null),
            "GET /api/hrm/my/separation" => ("/api/hrm/my/separation", null),
            "GET /api/hrm/me/exit" => ("/api/hrm/me/exit", null), // S1.71c
            "GET /api/hrm/separations" => ("/api/hrm/separations", null),
            "GET /api/hrm/alumni" => ("/api/hrm/alumni", null),
            "GET /api/hrm/separations/{id:guid}" => ($"/api/hrm/separations/{m.SepRead}", null),
            "GET /api/hrm/employments/{id:guid}/clearance" => ($"/api/hrm/employments/{m.Employment}/clearance", null),
            "POST /api/hrm/separations" => ("/api/hrm/separations", Json(new { employmentId = m.SepNew, kind = "other", lastWorkingDay = Iso(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30)), note = "Probe exit" })),
            "POST /api/hrm/separations/{id:guid}/reverse" => ($"/api/hrm/separations/{m.SepReverse}/reverse", Json(new { reason = "Probe: recorded by mistake", rowVersion = m.SepReverseVersion })),
            "PUT /api/hrm/separations/{id:guid}/exit-data" => ($"/api/hrm/separations/{m.SepExit}/exit-data", Json(new { isRehireEligible = true, rehireNote = "Probe note", rowVersion = m.SepExitVersion })),
            "POST /api/hrm/separations/{id:guid}/letters/{letterType}" => ($"/api/hrm/separations/{m.SepExit}/letters/relieving", Json(new { })),
            "GET /api/hrm/probations" => ("/api/hrm/probations", null),
            "POST /api/hrm/probations/{id:guid}/proposal" => ($"/api/hrm/probations/{m.SepProbation}/proposal", Json(new { outcome = "confirm", comments = "Probe proposal" })),
            "POST /api/hrm/loans/{id:guid}/receipts" => ($"/api/hrm/loans/{m.LoanActive}/receipts", Json(new { amount = 100m, date = "2025-01-03", reference = "PROBE-RCPT" })),
            "GET /api/hrm/loan-reports/outstanding" => ($"/api/hrm/loan-reports/outstanding?companyId={m.Org.Company}", null),
            "GET /api/hrm/loan-reports/reconciliation" => ($"/api/hrm/loan-reports/reconciliation?companyId={m.Org.Company}", null),
            "GET /api/hrm/pay-input-names" => ("/api/hrm/pay-input-names", null),
            // S1.48: forms (create, change, detail, new version, retire), a draft version (schema, publish), a published version's preview and a response (start, mine, detail, answers, submit).
            "POST /api/hrm/forms" => ("/api/hrm/forms", Json(new { companyId = m.Org.Company, code = "FP" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe form" }, purpose = "custom" })),
            "PUT /api/hrm/forms/{id:guid}" => ($"/api/hrm/forms/{m.FormDraftForm}", Json(new { rowVersion = m.FormDraftFormVersion, nameI18n = new { en = "Probe form renamed" } })),
            "GET /api/hrm/forms/{id:guid}/detail" => ($"/api/hrm/forms/{m.FormActiveForm}/detail", null),
            "POST /api/hrm/forms/{id:guid}/versions" => ($"/api/hrm/forms/{m.FormActiveForm}/versions", null),
            "POST /api/hrm/forms/{id:guid}/retire" => ($"/api/hrm/forms/{m.FormActiveForm}/retire", null),
            "PUT /api/hrm/form-versions/{id:guid}/schema" => ($"/api/hrm/form-versions/{m.FormDraft}/schema", Json(new { schema = FormSchema, rowVersion = m.FormDraftVersion })),
            "POST /api/hrm/form-versions/{id:guid}/publish" => ($"/api/hrm/form-versions/{m.FormDraft}/publish", null),
            "GET /api/hrm/form-versions/{id:guid}/preview" => ($"/api/hrm/form-versions/{m.FormActive}/preview", null),
            "POST /api/hrm/form-responses" => ("/api/hrm/form-responses", Json(new { formVersionId = m.FormActive, subjectEmploymentId = m.LoanEmployment, respondentEmploymentId = m.LoanEmployment, contextType = "review", contextId = Guid.CreateVersion7() })),
            "GET /api/hrm/form-responses/mine" => ($"/api/hrm/form-responses/mine?subjectEmploymentId={m.LoanEmployment}", null),
            "GET /api/hrm/form-responses/{id:guid}/detail" => ($"/api/hrm/form-responses/{m.FormResponse}/detail", null),
            "PUT /api/hrm/form-responses/{id:guid}/answers" => ($"/api/hrm/form-responses/{m.FormResponse}/answers", Json(new { answers = new { note = "Probe" }, rowVersion = m.FormResponseVersion })),
            "POST /api/hrm/form-responses/{id:guid}/submit" => ($"/api/hrm/form-responses/{m.FormResponse}/submit", null),
            "GET /api/hrm/attendance/adjustments/{id:guid}" => ($"/api/hrm/attendance/adjustments/{m.Adjustment}", null),
            // S1.45: the payroll journal export. Placeholders here; JournalTargetAsync replaces the ids with A's own event and export (the other customer's ids are never found).
            "GET /api/hrm/journals/waiting" => ($"/api/hrm/journals/waiting?companyId={m.Org.Company}", null),
            "POST /api/hrm/journals/preview" => ("/api/hrm/journals/preview", Json(new { companyId = m.Org.Company, eventIds = Array.Empty<Guid>() })),
            "POST /api/hrm/journals/exports" => ("/api/hrm/journals/exports", Json(new { companyId = m.Org.Company, eventIds = new[] { Guid.NewGuid() }, format = "neutral_csv" })),
            "GET /api/hrm/journals/exports" => ($"/api/hrm/journals/exports?companyId={m.Org.Company}", null),
            "GET /api/hrm/journals/exports/{id:guid}/file" => ($"/api/hrm/journals/exports/{Guid.NewGuid()}/file?companyId={m.Org.Company}", null),
            "POST /api/hrm/journals/events/{id:guid}/reverse" => ($"/api/hrm/journals/events/{Guid.NewGuid()}/reverse?companyId={m.Org.Company}", null),
            "GET /api/hrm/pay-runs/{id:guid}/journal" => ($"/api/hrm/pay-runs/{m.PayRun}/journal", null),
            "POST /api/hrm/pay-runs/{id:guid}/journal/export" => ($"/api/hrm/pay-runs/{m.PayRun}/journal/export", Json(new { format = "neutral_csv" })),
            // S1.62a: the id routes of the parallel-run tool; ParallelSetupAsync re-points them at A's comparison.
            var key when key.Contains("/api/hrm/parallel-", StringComparison.Ordinal) => (endpoint.Pattern.Replace("{id:guid}", Guid.NewGuid().ToString(), StringComparison.Ordinal), null),
            // S1.64a: attendance sites; SiteSetupAsync makes the real target.
            var key when SiteRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.64b: phone punches, location notices and exceptions; LocationSetupAsync makes the real target.
            var key when LocationRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.66a: recruitment; RecruitmentSetupAsync makes the real target.
            var key when key.Contains("/api/hrm/recruitment/", StringComparison.Ordinal) => (endpoint.Pattern, null),
            // G21: placeholder; KioskPinSetupAsync makes A's own material and replaces it.
            var key when KioskPinRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.67a: placeholder; TaskSetupAsync makes A's own material and replaces it.
            var key when TaskRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.81b: placeholder; TrailSetupAsync makes A's own material and replaces it.
            var key when TrailRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.90: placeholder; TimesheetSetupAsync makes A's own material and replaces it.
            var key when TimesheetRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.72a: placeholder; CaseSetupAsync makes A's own material and replaces it.
            var key when CaseRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.72c: placeholder; HelpdeskSetupAsync makes A's own material and replaces it.
            var key when HelpdeskRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.72c instalment 2: placeholder; EngagementSetupAsync makes A's own material and replaces it.
            var key when EngagementRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.72d: placeholder; AssetSetupAsync makes A's own material and replaces it.
            var key when AssetRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.73a instalment 2: placeholder; RecordSetupAsync makes A's own material and replaces it.
            var key when RecordRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            // S1.73c, S1.73d: placeholder; TalentSetupAsync makes A's own material and replaces it.
            var key when TalentRoute(endpoint.Pattern) => (endpoint.Pattern, null),
            var key => throw new InvalidOperationException($"No probe target for HR endpoint {key}; extend HrmProbe."),
        };
    }

    /// <summary>A new set of A's probation assignments (S1.23a), on top of the material's set of 2020.</summary>
    private static readonly string[] Permanent = ["permanent"];

    private static object SetBody(Material m) => new
    {
        companyId = m.Org.Company, policyType = "probation", effectiveFrom = m.SetFrom.AddDays(1), basedOn = m.SetFrom,
        assignments = new[] { new { policyId = m.Policy, precedence = 1, rule = new { conditions = Array.Empty<object>() } } },
    };

    /// <summary>A hire of a new person (S1.20b) into the org unit and branch.</summary>
    private static object HireBody(Hire org, string name) => new
    {
        person = new { firstName = name + Guid.NewGuid().ToString("N")[..8], gender = "unspecified" },
        companyId = org.Company,
        employeeType = "permanent",
        joiningDate = "2024-01-01",
        assignment = new { orgUnitId = org.OrgUnit, branchId = org.Branch, title = "Probe officer" },
    };

    /// <summary>A transfer of the probe's first employment to the customer's second company (S1.20c).</summary>
    private static object Transfer(Material m) => new
    {
        toCompanyId = m.To.Company,
        effectiveDate = "2025-07-01",
        assignment = new { orgUnitId = m.To.OrgUnit, branchId = m.To.Branch, title = "Transferred probe" },
        rowVersion = m.EmploymentVersion,
    };

    /// <summary>A change that applies at once (acting charges need no approval by default), dated after the probe's joining date.</summary>
    private static object Acting(long rowVersion) => new
    {
        kind = "acting", reasonCode = "acting_start", effectiveDate = "2025-06-01", assignment = new { title = "Acting probe lead" }, rowVersion,
    };

    /// <summary>
    /// Where a customer's probe hires: the seeded org unit row (its company and that company's default branch, rule SC-2), and two
    /// fresh users of that customer (one linked to the first employment, one free to link). Written directly: the isolation host
    /// has no organisation set-up of its own to call.
    /// </summary>
    private async Task<(Hire Org, Guid Linked, Guid Free)> HireSetupAsync(string code, CancellationToken ct)
    {
        var org = await OrgAsync(code, ct);
        await using var c = await fx.OpenAdminAsync(code, ct);
        var (linked, free) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var n = Guid.NewGuid().ToString("N")[..10];
        await using (var command = new NpgsqlCommand("""
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $3, $3 || '@probe.test', $3, 'en', 'Asia/Karachi', false, 'active', now(), $4, now(), $4),
                   ($2, $3 || 'f', $3 || 'f@probe.test', $3, 'en', 'Asia/Karachi', false, 'active', now(), $4, now(), $4)
            """, c))
        {
            foreach (var v in new object[] { linked, free, "hp" + n, BaselineSeed.SystemUserId })
            {
                command.Parameters.Add(new NpgsqlParameter { Value = v });
            }

            await command.ExecuteNonQueryAsync(ct);
        }

        return (org, linked, free);
    }

    /// <summary>A fresh org unit row (with its company) and that company's default branch (rule SC-2).</summary>
    private async Task<Hire> OrgAsync(string code, CancellationToken ct)
    {
        // The probe's own unit (not the shared seeded row the kernel suite deletes as its positive control): positions and people sit in it,
        // and a unit in use cannot be switched off (S1.22b).
        var unit = await fx.SeedAsync(code, IsolationFixture.Table("org.org_units"), ct);
        var company = (Guid)unit["company_id"]!;
        await using var c = await fx.OpenAdminAsync(code, ct);
        Guid branch;
        await using (var command = new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at limit 1", c))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = company });
            branch = (Guid)(await command.ExecuteScalarAsync(ct))!;
        }

        return new Hire(company, (Guid)unit["id"]!, branch);
    }

    /// <summary>
    /// A second company of the customer (S1.20c transfers) with an org unit, made through its own API; the company gets its default
    /// branch from rule SC-2. The seeded rows of the fixture all share one company, so this one is made separately.
    /// </summary>
    private async Task<Hire> SecondCompanyAsync(string host, string token, string code, CancellationToken ct)
    {
        var seeded = await fx.RowAsync(code, IsolationFixture.Table("org.org_units"), ct);
        var n = "TR" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var company = (await PostAsync(host, token, "/api/org/companies", new
        {
            code = n, nameI18n = new { en = "Company " + n }, legalName = "Company " + n + " Limited", countryCode = "PK", baseCurrencyCode = "PKR",
            defaultLanguage = "en", costCenterModel = "none", status = "active", isActive = true,
        }, ct)).GetProperty("id").GetGuid();
        var unit = (await PostAsync(host, token, "/api/org/org-units", new { companyId = company, code = n, nameI18n = new { en = "Unit " + n }, unitTypeId = (Guid)seeded["unit_type_id"]!, isActive = true }, ct)).GetProperty("id").GetGuid();
        await using var c = await fx.OpenAdminAsync(code, ct);
        await using var command = new NpgsqlCommand("select id from org.branches where company_id = $1 order by created_at limit 1", c);
        command.Parameters.Add(new NpgsqlParameter { Value = company });
        return new Hire(company, unit, (Guid)(await command.ExecuteScalarAsync(ct))!);
    }

    /// <summary>
    /// A random suffix of letters only for a probe person's name. The duplicate check compares names without their digits (<c>PeopleCatalogue.NormalizeName</c>),
    /// so a hex suffix shrinks to its few letters and two probe people born on the same day were sometimes refused as possible duplicates.
    /// </summary>
    private static string LetterSuffix(int length) => new([.. Guid.NewGuid().ToString("N")[..length].Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16)))]);

    /// <summary>Fresh records in one customer, made through its own API (allow-all access in the isolation host).</summary>
    private async Task<Material> MaterialAsync(string host, string token, CancellationToken ct)
    {
        var first = "Iso" + LetterSuffix(10);
        var birth = new DateOnly(1980, 1, 1).AddDays(Random.Shared.Next(0, 9000)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var cnic = string.Concat(Enumerable.Range(0, 13).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var created = await PostAsync(host, token, "/api/hrm/persons", new
        {
            firstName = first,
            lastName = "Probe",
            gender = "female",
            dateOfBirth = birth,
            identifiers = new[] { new { kind = "cnic", countryCode = "PK", value = cnic } },
            contacts = new[] { new { kind = "mobile", value = "0300-1234567", isPrimary = true } },
            addresses = new[] { new { kind = "permanent", address = new { line1 = "House 1" }, validFrom = "2020-01-01" } },
            relations = new[] { new { relation = "spouse", fullName = "Probe Spouse", isEmergencyContact = true } },
            qualifications = new[] { new { kind = "education", title = "BSc" } },
        }, ct);
        var person = created.GetProperty("id").GetGuid();
        var into = (await PostAsync(host, token, "/api/hrm/persons", new { firstName = "Into" + first, gender = "male" }, ct)).GetProperty("id").GetGuid();
        await PostAsync(host, token, "/api/hrm/persons", new { firstName = first, lastName = "Probe", gender = "female", dateOfBirth = birth, duplicates = "review" }, ct);
        var match = (await OpenCasesAsync(host, token, null, ct)).Last(c => c.GetProperty("other").GetProperty("id").GetGuid() == person);
        async Task<(Guid Id, long Version)> FirstOf(string list)
        {
            var row = (await GetAsync(host, token, $"{list}?personId={person}", ct)).GetProperty("items")[0];
            return (row.GetProperty("id").GetGuid(), row.GetProperty("rowVersion").GetInt64());
        }

        var identifier = await FirstOf("/api/hrm/person-identifiers");
        var contact = await FirstOf("/api/hrm/person-contacts");
        var address = await FirstOf("/api/hrm/person-addresses");
        var relation = await FirstOf("/api/hrm/person-relations");
        var qualification = await FirstOf("/api/hrm/person-qualifications");

        // S1.20b: two employments of new persons, the first linked to a user of this customer.
        var (org, linkedUser, freeUser) = await HireSetupAsync(host == fx.HostA ? fx.CodeA : fx.CodeB, ct);

        // S1.23a: a probation policy (version 1 active, assigned to permanent employees from 2020) and a second policy left as a draft.
        var policy = await PostAsync(host, token, "/api/hrm/policies", new { companyId = org.Company, policyType = "probation", code = "PR" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe probation" }, parameters = new { months = 3 } }, ct);
        var policyId = policy.GetProperty("id").GetGuid();
        var v1 = policy.GetProperty("versions")[0];
        await OkAsync(host, token, $"/api/hrm/policy-versions/{v1.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = "2020-01-01", rowVersion = v1.GetProperty("rowVersion").GetInt64() }, ct);
        // The company is shared by every material of this customer: the new set starts a day after the newest one.
        var sets = await GetAsync(host, token, $"/api/hrm/policy-assignment-sets?companyId={org.Company}&policyType=probation", ct);
        DateOnly? latest = sets.GetProperty("latestFrom").ValueKind == JsonValueKind.String ? DateOnly.Parse(sets.GetProperty("latestFrom").GetString()!, System.Globalization.CultureInfo.InvariantCulture) : null;
        var setFrom = (latest ?? new DateOnly(2019, 12, 31)).AddDays(1);
        await OkAsync(host, token, "/api/hrm/policy-assignment-sets/activate", new
        {
            companyId = org.Company, policyType = "probation", effectiveFrom = setFrom, basedOn = latest,
            assignments = new[] { new { policyId, precedence = 1, rule = new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } } } },
        }, ct);
        var policyVersion = (await GetAsync(host, token, $"/api/hrm/policies/{policyId}/detail", ct)).GetProperty("rowVersion").GetInt64();
        var draftPolicy = await PostAsync(host, token, "/api/hrm/policies", new { companyId = org.Company, policyType = "notice_period", code = "NP" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe notice" }, parameters = new { bands = new[] { new { serviceMonthsFrom = 0, days = 30 } } } }, ct);
        var draft = draftPolicy.GetProperty("versions")[0];
        var hired = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Employed"), ct)).GetProperty("employment");
        var employment = hired.GetProperty("id").GetGuid();
        var linked = await SendAsync(host, token, HttpMethod.Put, $"/api/hrm/employments/{employment}/user", Json(new { userId = linkedUser, rowVersion = hired.GetProperty("rowVersion").GetInt64() }), hints: false, ct);
        var linkedVersion = linked.Status == HttpStatusCode.OK ? JsonDocument.Parse(linked.Body).RootElement.GetProperty("rowVersion").GetInt64()
            : throw new InvalidOperationException($"HR probe material user link: {(int)linked.Status} {Short(linked.Body)}");
        var second = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Unlinked"), ct)).GetProperty("employment");
        var position = await PostAsync(host, token, "/api/hrm/positions", new { companyId = org.Company, positionCode = "ISO-" + Guid.NewGuid().ToString("N")[..10], title = "Probe post", orgUnitId = org.OrgUnit, validFrom = "2020-01-01" }, ct);

        // S1.20c: a second company to transfer to; a former employment (its separation written directly: separations are S1.25's);
        // a contract of the first employment; its probation (permanent employees start with one by default).
        var code = host == fx.HostA ? fx.CodeA : fx.CodeB;
        var to = await SecondCompanyAsync(host, token, code, ct);
        var former = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Former"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var command = new NpgsqlCommand("update hrm.employments set status = 'separated', separation_date = '2024-12-31', row_version = row_version + 1 where id = $1", c);
            command.Parameters.Add(new NpgsqlParameter { Value = former });
            await command.ExecuteNonQueryAsync(ct);
        }

        var contract = await PostAsync(host, token, $"/api/hrm/employments/{employment}/contracts", new { startDate = "2024-01-01", endDate = "2024-12-31", terms = new { hours = "40" } }, ct);
        // G3 (R-3837): the newest contract decides the employee's end date, so a later one stands here; the contracts the probe then records are older and leave the employment (and its version) as it is.
        await PostAsync(host, token, $"/api/hrm/employments/{employment}/contracts", new { startDate = "2030-01-01", endDate = "2030-12-31" }, ct);
        linkedVersion = (await GetAsync(host, token, $"/api/hrm/employments/{employment}", ct)).GetProperty("rowVersion").GetInt64();
        var probation = (await GetAsync(host, token, $"/api/hrm/probation-records?employmentId={employment}", ct)).GetProperty("items")[0];

        // S1.20d: a cash payment account (written directly: a change through the API waits for a second person) and an EOBI registration.
        var account = Guid.CreateVersion7();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var command = new NpgsqlCommand("""
                insert into hrm.employee_bank_accounts (id, company_id, employment_id, payment_mode, split_kind, priority, valid_from, created_at, created_by, updated_at, updated_by)
                select $1, company_id, id, 'cash', 'remainder', 1, '2024-01-01', now(), $2, now(), $2 from hrm.employments where id = $3
                """, c);
            command.Parameters.Add(new NpgsqlParameter { Value = account });
            command.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
            command.Parameters.Add(new NpgsqlParameter { Value = employment });
            await command.ExecuteNonQueryAsync(ct);
        }

        var registration = await PostAsync(host, token, $"/api/hrm/employments/{employment}/statutory-registrations", new { scheme = "eobi", isApplicable = true, registrationNo = "EOBI-" + cnic, validFrom = "2024-01-01" }, ct);
        // S1.27a: a third employment linked to the probe's own token user (web and QR punches), a badge number mapped for all devices (kiosk), A's location and its QR code.
        var punching = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Punching"), ct)).GetProperty("employment");
        var ownAccount = Guid.CreateVersion7();
        var badge = "PB" + Guid.NewGuid().ToString("N")[..8];
        Guid location;
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            // The token's own user cannot be linked through the API (a user cannot link themselves, FR-HRM-EMP-17), so the link is written directly.
            await using (var unlink = new NpgsqlCommand("update hrm.employments set user_ref = null where user_ref = $1", c))
            {
                unlink.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId }); // the material is made again for every endpoint
                await unlink.ExecuteNonQueryAsync(ct);
            }

            await using (var link = new NpgsqlCommand("update hrm.employments set user_ref = $1, row_version = row_version + 1 where id = $2", c))
            {
                link.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
                link.Parameters.Add(new NpgsqlParameter { Value = punching.GetProperty("id").GetGuid() });
                await link.ExecuteNonQueryAsync(ct);
            }

            // S1.68c: the token user's own payment account (the reveal of one's own accounts names it; A's other account belongs to another employment).
            await using (var own = new NpgsqlCommand("""
                insert into hrm.employee_bank_accounts (id, company_id, employment_id, payment_mode, split_kind, priority, valid_from, created_at, created_by, updated_at, updated_by)
                select $1, company_id, id, 'cash', 'remainder', 1, '2024-01-01', now(), $2, now(), $2 from hrm.employments where id = $3
                """, c))
            {
                own.Parameters.Add(new NpgsqlParameter { Value = ownAccount });
                own.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
                own.Parameters.Add(new NpgsqlParameter { Value = punching.GetProperty("id").GetGuid() });
                await own.ExecuteNonQueryAsync(ct);
            }

            await using (var command = new NpgsqlCommand("""
                insert into hrm.device_user_maps (id, company_id, device_id, device_user_no, employment_id, valid_from, created_at, created_by, updated_at, updated_by)
                values ($1, $2, null, $3, $4, '2024-01-01', now(), $5, now(), $5)
                """, c))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
                command.Parameters.Add(new NpgsqlParameter { Value = org.Company });
                command.Parameters.Add(new NpgsqlParameter { Value = badge });
                command.Parameters.Add(new NpgsqlParameter { Value = punching.GetProperty("id").GetGuid() });
                command.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
                await command.ExecuteNonQueryAsync(ct);
            }

        }

        var seededLocation = await fx.RowAsync(code, IsolationFixture.Table("org.locations"), ct); // the fixture's own location, of the same company as the org unit
        location = (Guid)seededLocation["id"]!;
        if ((Guid)seededLocation["company_id"]! != org.Company)
        {
            throw new InvalidOperationException("HR probe material: the seeded location and org unit belong to different companies.");
        }

        // Somebody else has the code of the gate shown (X3, R-3348): the probe user punches with it.
        var shown = await GetAsync(host, fx.Tenancy.Token(host == fx.HostA ? fx.CodeA : fx.CodeB, user: freeUser), $"/api/hrm/attendance/qr-code?companyId={org.Company}&locationId={location}", ct);
        // S1.34a: a pay group of the probe's company with the periods of tax year 2024 (a monthly group starting in July).
        var group = await PostAsync(host, token, "/api/hrm/pay-groups", new { companyId = org.Company, code = "PG" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe group" }, frequency = "monthly", taxYearStartMonth = 7 }, ct);
        var groupId = group.GetProperty("id").GetGuid();
        await PostAsync(host, token, $"/api/hrm/pay-groups/{groupId}/periods/generate", new { taxYear = 2024 }, ct);
        var period = (await GetAsync(host, token, $"/api/hrm/pay-periods?payGroupId={groupId}", ct)).GetProperty("items")[0];
        // S1.34b: a component and a salary structure of the probe's company.
        var component = await PostAsync(host, token, "/api/hrm/pay-components", new { companyId = org.Company, code = "C" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe component" }, kind = "earning", payslipOrder = 1 }, ct);
        var structure = await PostAsync(host, token, "/api/hrm/salary-structures", new { companyId = org.Company, code = "S" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe structure" } }, ct);
        // The component list of a structure is held for a second person by default, so the one component of the probe's structure is written directly.
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var insert = new NpgsqlCommand("""
                insert into hrm.salary_structure_components (id, structure_id, component_id, evaluation_order, is_mandatory, currency_code, valid_from, created_at, created_by, updated_at, updated_by)
                select $1, $2, $3, 1, false, base_currency_code, date '2020-01-01', now(), $4, now(), $4 from org.companies where id = $5
                """, c);
            insert.Parameters.Add(new NpgsqlParameter { Value = Guid.CreateVersion7() });
            insert.Parameters.Add(new NpgsqlParameter { Value = structure.GetProperty("id").GetGuid() });
            insert.Parameters.Add(new NpgsqlParameter { Value = component.GetProperty("id").GetGuid() });
            insert.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
            insert.Parameters.Add(new NpgsqlParameter { Value = org.Company });
            await insert.ExecuteNonQueryAsync(ct);
        }

        // S1.28a: a shift and a draft roster of the week of 4 March 2030 with one working day of the first employment.
        var shift = await PostAsync(host, token, "/api/hrm/shifts", new { companyId = org.Company, code = "SH" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe shift" }, shiftType = "fixed", startTime = "08:00", endTime = "16:00", crossesMidnight = false, minFullDayMinutes = 420 }, ct);
        var roster = await PostAsync(host, token, "/api/hrm/rosters", new { companyId = org.Company, name = "Probe week", orgUnitId = org.OrgUnit, periodStart = "2030-03-04", periodEnd = "2030-03-10" }, ct);
        await PutAsync(host, token, $"/api/hrm/rosters/{roster.GetProperty("id").GetGuid()}/days", new { changes = new[] { new { employmentId = employment, workDate = "2030-03-04", dayType = "working", shiftId = shift.GetProperty("id").GetGuid() } } }, ct);
        roster = await GetAsync(host, token, $"/api/hrm/rosters/{roster.GetProperty("id").GetGuid()}", ct); // with its day it has a new version (G25, R-3809)
        // S1.27b: the biometric switch of the company, a pushing and a pulling device at A's location, a consented mapping, a mapping with a removal task and an unmapped punch.
        await PutAsync(host, token, "/api/cfg/settings/hrm.att.biometric_enabled", new { layer = "company", scopeId = org.Company, value = true, reason = "probe" }, ct);
        var pushDevice = await PostAsync(host, token, "/api/hrm/attendance/devices", new { companyId = org.Company, locationId = location, serialNo = "SN" + Guid.NewGuid().ToString("N")[..10], provider = "generic_push", credentials = PushSecret }, ct);
        var pullDevice = await PostAsync(host, token, "/api/hrm/attendance/devices", new { companyId = org.Company, locationId = location, serialNo = "SN" + Guid.NewGuid().ToString("N")[..10], provider = "zkteco", host = "127.0.0.1", port = 9, protocol = "tcp", credentials = "123456" }, ct);
        var mapNo = "M" + Guid.NewGuid().ToString("N")[..10];
        var map = await PostAsync(host, token, "/api/hrm/attendance/device-maps", new { companyId = org.Company, deviceId = pushDevice.GetProperty("id").GetGuid(), deviceUserNo = mapNo, employmentId = employment, consentDate = "2024-01-01" }, ct);
        var mapRow = map.GetProperty("map");
        var removalMap = Guid.CreateVersion7();
        var unmapped = Guid.CreateVersion7();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using (var command = new NpgsqlCommand("""
                insert into hrm.device_user_maps (id, company_id, device_id, device_user_no, employment_id, consent_at, valid_from, valid_to, removal_due_at, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, '2023-01-01', '2023-01-01', '2024-01-01', now(), now(), $6, now(), $6)
                """, c))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = removalMap });
                command.Parameters.Add(new NpgsqlParameter { Value = org.Company });
                command.Parameters.Add(new NpgsqlParameter { Value = pushDevice.GetProperty("id").GetGuid() });
                command.Parameters.Add(new NpgsqlParameter { Value = "R" + Guid.NewGuid().ToString("N")[..10] });
                command.Parameters.Add(new NpgsqlParameter { Value = employment });
                command.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
                await command.ExecuteNonQueryAsync(ct);
            }

            await using (var command = new NpgsqlCommand("""
                insert into hrm.unmapped_punches (id, company_id, device_id, device_user_no, punched_at, direction, idempotency_key, received_at, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, '2030-01-01T03:00:00Z', 'in', $5, now(), 'open', now(), $6, now(), $6)
                """, c))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = unmapped });
                command.Parameters.Add(new NpgsqlParameter { Value = org.Company });
                command.Parameters.Add(new NpgsqlParameter { Value = pushDevice.GetProperty("id").GetGuid() });
                command.Parameters.Add(new NpgsqlParameter { Value = "U" + Guid.NewGuid().ToString("N")[..10] });
                command.Parameters.Add(new NpgsqlParameter { Value = "probe-" + Guid.NewGuid().ToString("N") });
                command.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
                await command.ExecuteNonQueryAsync(ct);
            }
        }

        // S1.32a: a leave type of the probe's company and an opening balance of the first employment.
        var leaveType = await PostAsync(host, token, "/api/hrm/leave-types", new
        {
            companyId = org.Company, code = "LV" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe annual", ur = "آزمائشی سالانہ" }, isPaid = true,
            counting = "working_days", unit = "day", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, ct);
        var leaveEntry = await PostAsync(host, token, $"/api/hrm/employments/{employment}/leave-ledger", new { leaveTypeId = leaveType.GetProperty("id").GetGuid(), kind = "opening", quantity = 2, entryDate = "2024-01-01", reason = "Probe opening" }, ct);

        // S1.32b: a leave policy listing the type (assigned to permanent employees, as the probation one), a draft request of the first employment, an
        // approved request with its day and a year-end preview (written directly: the approval is the workflow's, the preview the job's), and a separated
        // employment moved to the second company (written directly: transfers are S1.20c's) with a balance of a type the new company does not have.
        var leaveTypeId = leaveType.GetProperty("id").GetGuid();
        var leavePolicy = await PostAsync(host, token, "/api/hrm/policies", new
        {
            companyId = org.Company, policyType = "leave", code = "LP" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe leave policy" },
            parameters = new { types = new[] { new { leaveType = leaveType.GetProperty("code").GetString(), entitlement = new { model = "manual" }, negativeLimit = 100 } } },
        }, ct);
        var lv1 = leavePolicy.GetProperty("versions")[0];
        await OkAsync(host, token, $"/api/hrm/policy-versions/{lv1.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = "2020-01-01", rowVersion = lv1.GetProperty("rowVersion").GetInt64() }, ct);
        var leaveSets = await GetAsync(host, token, $"/api/hrm/policy-assignment-sets?companyId={org.Company}&policyType=leave", ct);
        DateOnly? leaveLatest = leaveSets.GetProperty("latestFrom").ValueKind == JsonValueKind.String ? DateOnly.Parse(leaveSets.GetProperty("latestFrom").GetString()!, System.Globalization.CultureInfo.InvariantCulture) : null;
        await OkAsync(host, token, "/api/hrm/policy-assignment-sets/activate", new
        {
            companyId = org.Company, policyType = "leave", effectiveFrom = (leaveLatest ?? new DateOnly(2019, 12, 31)).AddDays(1), basedOn = leaveLatest,
            assignments = new[] { new { policyId = leavePolicy.GetProperty("id").GetGuid(), precedence = 1, rule = new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } } } },
        }, ct);
        var leaveDraft = await PostAsync(host, token, "/api/hrm/leave-requests", new { employmentId = employment, leaveTypeId, startDate = "2025-06-02", submit = false }, ct);
        var leaveApproved = Guid.CreateVersion7();
        var yearEndRun = Guid.CreateVersion7();
        var toLeaveType = (await PostAsync(host, token, "/api/hrm/leave-types", new
        {
            companyId = to.Company, code = "LT" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe leave there", ur = "آزمائشی رخصت" }, isPaid = true,
            counting = "working_days", unit = "day", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, ct)).GetProperty("id").GetGuid();
        var mover = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Mover"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        await PostAsync(host, token, $"/api/hrm/employments/{mover}/leave-ledger", new { leaveTypeId, kind = "opening", quantity = 3, entryDate = "2024-06-01", reason = "Probe opening" }, ct);
        Guid formerPerson;
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using (var separate = new NpgsqlCommand("update hrm.employments set status = 'separated', separation_date = '2024-12-31', row_version = row_version + 1 where id = $1", c))
            {
                separate.Parameters.Add(new NpgsqlParameter { Value = mover });
                await separate.ExecuteNonQueryAsync(ct);
            }

            await using var command = new NpgsqlCommand("select person_id from hrm.employments where id = $1", c);
            command.Parameters.Add(new NpgsqlParameter { Value = mover });
            formerPerson = (Guid)(await command.ExecuteScalarAsync(ct))!;
        }

        var rehired = await PostAsync(host, token, "/api/hrm/employments", new
        {
            personId = formerPerson, companyId = to.Company, employeeType = "permanent", joiningDate = "2025-01-01",
            assignment = new { orgUnitId = to.OrgUnit, branchId = to.Branch, title = "Probe officer" },
        }, ct);
        var moved = (rehired.TryGetProperty("employment", out var movedEmployment) ? movedEmployment : rehired).GetProperty("id").GetGuid();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            async Task Exec(string sql, params object[] values)
            {
                await using var command = new NpgsqlCommand(sql, c);
                foreach (var value in values)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                await command.ExecuteNonQueryAsync(ct);
            }

            var by = BaselineSeed.SystemUserId;
            await Exec("update hrm.employments set previous_employment_id = $2, row_version = row_version + 1 where id = $1", moved, mover);
            await Exec("""
                insert into hrm.employment_events (id, company_id, employment_id, kind, reason_code, effective_date, carry_over, changes, status, created_at, created_by, updated_at, updated_by)
                select $1, company_id, id, 'separation', 'transfer', '2025-01-01', '{"service":"keep","leave":"carry","loans":"carry"}'::jsonb,
                       jsonb_build_object('transfer', jsonb_build_object('to_employment_id', $2::text)), 'effective', now(), $4, now(), $4 from hrm.employments where id = $3
                """, Guid.CreateVersion7(), moved, mover, by);
            await Exec("""
                insert into hrm.leave_requests (id, company_id, request_no, employment_id, leave_type_id, start_date, end_date, start_part, end_part, days, file_ids, status, custom,
                                                created_at, created_by, updated_at, updated_by)
                values ($1, $2, 'PROBE-' || $1::text, $3, $4, '2025-05-05', '2025-05-05', 'full', 'full', 1, '{}', 'approved', '{}'::jsonb, now(), $5, now(), $5)
                """, leaveApproved, org.Company, employment, leaveTypeId, by);
            await Exec("""
                insert into hrm.leave_request_days (id, company_id, leave_request_id, employment_id, leave_date, quantity, is_paid, request_status, day_kind, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, '2025-05-05', 1, true, 'approved', 'leave', now(), $5, now(), $5)
                """, Guid.CreateVersion7(), org.Company, leaveApproved, employment, by);
            await Exec("""
                insert into hrm.leave_year_end_runs (id, company_id, leave_year, summary, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, 2023, jsonb_build_object('leaveYear', 2023, 'types', jsonb_build_array(jsonb_build_object('leaveTypeId', $3::text, 'code', 'X', 'yearStart', '2023-01-01', 'yearEnd', '2023-12-31')), 'lines', '[]'::jsonb),
                        'preview', now(), $4, now(), $4)
                """, yearEndRun, org.Company, leaveTypeId, by);
        }

        // S1.29b: an attendance policy for every employee (overtime on working days asked before the day), a processed day of the first employment in the
        // pay period of the material with a worked-out overtime entry and an applied warning penalty (written directly: the engine makes them).
        var attendance = await PostAsync(host, token, "/api/hrm/policies", new
        {
            companyId = org.Company, policyType = "attendance", code = "AT" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe attendance" },
            parameters = new
            {
                lateGraceMinutes = 10, earlyGraceMinutes = 10, absentBelowMinutes = 120, breakMode = "none", roundingMode = "none", shiftWindowMinutes = 120,
                weeklyOffWork = "record", holidayWork = "record", overtime = new { working = new { multiplier = 1.5, approval = "pre", compensation = "pay", countBeforeShift = false } },
            },
        }, ct);
        var av1 = attendance.GetProperty("versions")[0];
        await OkAsync(host, token, $"/api/hrm/policy-versions/{av1.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = "2020-01-01", rowVersion = av1.GetProperty("rowVersion").GetInt64() }, ct);
        var attendanceSets = await GetAsync(host, token, $"/api/hrm/policy-assignment-sets?companyId={org.Company}&policyType=attendance", ct);
        DateOnly? attendanceLatest = attendanceSets.GetProperty("latestFrom").ValueKind == JsonValueKind.String ? DateOnly.Parse(attendanceSets.GetProperty("latestFrom").GetString()!, System.Globalization.CultureInfo.InvariantCulture) : null;
        await OkAsync(host, token, "/api/hrm/policy-assignment-sets/activate", new
        {
            companyId = org.Company, policyType = "attendance", effectiveFrom = (attendanceLatest ?? new DateOnly(2019, 12, 31)).AddDays(1), basedOn = attendanceLatest,
            assignments = new[] { new { policyId = attendance.GetProperty("id").GetGuid(), precedence = 1, rule = new { conditions = Array.Empty<object>() } } },
        }, ct);
        var overtime = Guid.CreateVersion7();
        var penalty = Guid.CreateVersion7();
        // S1.31: an employment of its own in the pay group (moving the others in or out of a group with an unfinished run would be refused).
        var lockedEmployment = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Locked"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        var lockRun = Guid.CreateVersion7();
        var lockedAttendance = Guid.CreateVersion7();
        var adjustment = Guid.CreateVersion7();
        var adjustAttendance = Guid.CreateVersion7();
        Guid lockedPeriod;
        DateOnly lockedStart;
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            var by = BaselineSeed.SystemUserId;
            var periodId = Guid.CreateVersion7();
            var dayId = Guid.CreateVersion7();
            async Task Exec(string sql, params object[] values)
            {
                await using var command = new NpgsqlCommand(sql, c);
                foreach (var value in values)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                await command.ExecuteNonQueryAsync(ct);
            }

            await Exec("""
                insert into hrm.attendance_periods (id, company_id, pay_group_id, pay_period_id, period_start, period_end, status, created_at, created_by, updated_at, updated_by)
                select $1, company_id, pay_group_id, id, start_date, end_date, 'open', now(), $3, now(), $3 from hrm.pay_periods where id = $2
                """, periodId, period.GetProperty("id").GetGuid(), by);
            await Exec("""
                insert into hrm.attendance_days (id, company_id, employment_id, work_date, day_type, result, worked_minutes, late_minutes, early_minutes, overtime_minutes,
                                                 explanation, policy_version_id, period_id, processed_at, created_at, created_by, updated_at, updated_by)
                select $1, $2, $3, p.period_start, 'working', 'late', 480, 30, 0, 60, '{"rule":"late"}'::jsonb, $4, p.id, now(), now(), $5, now(), $5
                from hrm.attendance_periods p where p.id = $6
                """, dayId, org.Company, employment, av1.GetProperty("id").GetGuid(), by, periodId);
            await Exec("""
                insert into hrm.overtime_entries (id, company_id, employment_id, work_date, day_type, minutes, rate_multiplier, attendance_day_id, status, created_at, created_by, updated_at, updated_by)
                select $1, company_id, employment_id, work_date, 'working', 60, 1.5, id, 'calculated', now(), $3, now(), $3 from hrm.attendance_days where id = $2
                """, overtime, dayId, by);
            // G10: overtime that waits for the token user (somebody else's, asked by somebody else), written as the engine and the approval leave it.
            var waiting = ProbeCard(employment, "overtime");
            var instance = Guid.CreateVersion7();
            await Exec("""
                insert into wf.workflow_instances (id, company_id, version_id, document_type, document_id, requester_user_id, started_at, context, status, subject_user_ids, created_at, created_by, updated_at, updated_by)
                values ($1, $2, (select active_version_id from wf.workflow_definitions where code = 'hrm.overtime'), 'hrm.overtime', $3, (select id from iam.users where id <> $4 order by created_at, id limit 1), now(), '{}'::jsonb, 'running', '{}'::uuid[], now(), $4, now(), $4)
                """, instance, org.Company, waiting, by);
            await Exec("""
                insert into wf.workflow_tasks (id, instance_id, step_key, assignee_user_id, status, escalation_level, created_at, created_by, updated_at, updated_by)
                values ($1, $2, 'manager', $3, 'pending', 0, now(), $3, now(), $3)
                """, Guid.CreateVersion7(), instance, by);
            await Exec("""
                insert into hrm.overtime_entries (id, company_id, employment_id, work_date, day_type, minutes, requested_minutes, rate_multiplier, status, workflow_instance_id, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, 'working', 0, 60, 1.5, 'submitted', $5, now(), $6, now(), $6)
                """, waiting, org.Company, employment, new DateOnly(2030, 4, 1), instance, by);
            await Exec("""
                insert into hrm.attendance_penalties (id, company_id, employment_id, work_date, kind, minutes, occurrence, action, attendance_day_id, period_id, policy_version_id,
                                                      explanation, status, created_at, created_by, updated_at, updated_by)
                select $1, company_id, employment_id, work_date, 'late', 30, 4, 'warning', id, period_id, policy_version_id, '{"key":"hrm.att.penalty.warning"}'::jsonb, 'applied',
                       now(), $3, now(), $3 from hrm.attendance_days where id = $2
                """, penalty, dayId, by);

            // S1.31: the material's own employment in the pay group; the first pay period other than the one above locked by a calculated run (S1.35 makes
            // runs), which the reopen request probes; the pay period after it locked by HR, with a waiting adjustment of its fifth day carried into the next
            // period (an adjustment keeps its period from reopening, review S1.31 finding 2, so the two are apart).
            await Exec("update hrm.employment_assignments set pay_group_id = $1 where employment_id = $2", groupId, lockedEmployment);
            await Exec("""
                insert into hrm.pay_runs (id, company_id, run_no, pay_group_id, pay_period_id, kind, currency_code, stage_log, status, created_at, created_by, updated_at, updated_by)
                select $1, company_id, $2, pay_group_id, id, 'regular', 'PKR', '[]'::jsonb, 'calculated', now(), $3, now(), $3
                from hrm.pay_periods where pay_group_id = $4 and id <> $5 order by start_date limit 1
                """, lockRun, "PR-PROBE-" + Guid.NewGuid().ToString("N")[..8], by, groupId, period.GetProperty("id").GetGuid());
            await Exec("""
                insert into hrm.attendance_periods (id, company_id, pay_group_id, pay_period_id, period_start, period_end, status, locked_at, lock_kind, locked_by, locked_by_run_id,
                                                    created_at, created_by, updated_at, updated_by)
                select $1, r.company_id, r.pay_group_id, r.pay_period_id, p.start_date, p.end_date, 'locked', now(), 'payroll', $2, $3, now(), $2, now(), $2
                from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.id = $3
                """, lockedAttendance, by, lockRun);
            await Exec("""
                insert into hrm.attendance_periods (id, company_id, pay_group_id, pay_period_id, period_start, period_end, status, locked_at, lock_kind, locked_by,
                                                    created_at, created_by, updated_at, updated_by)
                select $1, n.company_id, n.pay_group_id, n.id, n.start_date, n.end_date, 'locked', now(), 'manual', $2, now(), $2, now(), $2
                from hrm.attendance_periods l join hrm.pay_periods n on n.pay_group_id = l.pay_group_id and n.start_date > l.period_end
                where l.id = $3 and not exists (select 1 from hrm.attendance_periods x where x.pay_period_id = n.id) order by n.start_date limit 1
                """, adjustAttendance, by, lockedAttendance);
            await Exec("""
                insert into hrm.attendance_adjustments (id, company_id, employment_id, period_id, from_date, to_date, kind, old_summary, new_summary, reason, target_pay_period_id,
                                                        status_history, status, created_at, created_by, updated_at, updated_by)
                select $1, p.company_id, $2, $3, p.period_start + 4, p.period_start + 4, 'attendance', '{"days":[]}'::jsonb, '{"days":[]}'::jsonb, 'Probe material',
                       (select n.id from hrm.pay_periods n where n.pay_group_id = p.pay_group_id and n.start_date > p.period_end order by n.start_date limit 1),
                       '[{"status":"submitted","at":"2024-09-01T00:00:00.000000Z"}]'::jsonb, 'submitted', now(), $4, now(), $4
                from hrm.attendance_periods p where p.id = $3
                """, adjustment, lockedEmployment, adjustAttendance, by);
            await using var read = new NpgsqlCommand("select (select pay_period_id from hrm.attendance_periods where id = $1), (select period_start from hrm.attendance_periods where id = $2)", c);
            read.Parameters.Add(new NpgsqlParameter { Value = lockedAttendance });
            read.Parameters.Add(new NpgsqlParameter { Value = adjustAttendance });
            await using var reader = await read.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            lockedPeriod = reader.GetGuid(0);
            lockedStart = DateOnly.FromDateTime(reader.GetDateTime(1)); // the HR-locked period: the days of the adjustment probes
        }

        // S1.35a: a one-time component, a run of the fourth pay period (after the periods S1.31 locks) with a pending input of the S1.31 employment, and the
        // fifth period with no run (for the create probe).
        var oneTime = (await PostAsync(host, token, "/api/hrm/pay-components", new
        {
            companyId = org.Company, code = "OT" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe one-time" }, kind = "earning", payslipOrder = 2, isRecurring = false, isOneTimeAllowed = true,
            version = new { validFrom = "2020-01-01", method = "manual", proRataRule = "none", statutoryFlags = new { } },
        }, ct)).GetProperty("id").GetGuid();
        var periods = (await GetAsync(host, token, $"/api/hrm/pay-periods?payGroupId={groupId}&limit=50", ct)).GetProperty("items").EnumerateArray()
            .OrderBy(x => x.GetProperty("startDate").GetString(), StringComparer.Ordinal).ToList();
        var runPeriod = periods[3].GetProperty("id").GetGuid();
        var freePeriod = periods[4].GetProperty("id").GetGuid();
        var payRun = (await PostAsync(host, token, "/api/hrm/pay-runs", new { payGroupId = groupId, payPeriodId = runPeriod }, ct)).GetProperty("id").GetGuid();
        // An entry of the probe's own user waits for a payroll manager (R-3415); the input in force is written as an approval leaves it.
        var waitingInput = (await PostAsync(host, token, "/api/hrm/pay-inputs", new { items = new[] { new { employmentId = lockedEmployment, payPeriodId = runPeriod, componentId = oneTime, amount = 100m } } }, ct))
            .GetProperty("requestIds")[0].GetGuid();
        var payInput = Guid.CreateVersion7();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await Recruitment.CareersSupport.ExecAsync(c, """
                insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, status, created_at, created_by, updated_at, updated_by)
                select $1, r.company_id, $3, r.pay_period_id, $4, 100, r.currency_code, 'manual', 'pending', now(), r.created_by, now(), r.created_by from hrm.pay_runs r where r.id = $2
                """, ct, payInput, payRun, lockedEmployment, oneTime);
        }


        // S1.42: a category, a draft claim and a submitted claim of the S1.31 employment; the submitted one is made over to another user, so the probe is not
        // the person who made it and may record decisions on it.
        var category = (await PostAsync(host, token, "/api/hrm/expense-categories", new
        {
            companyId = org.Company, code = "EC" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe category" }, requiresReceipt = false, kind = "general", flagsBlockSubmit = false, isActive = true,
        }, ct)).GetProperty("id").GetGuid();
        var context = await GetAsync(host, token, $"/api/hrm/expense-claims/new-context?employmentId={lockedEmployment}", ct);
        var claimCurrency = context.GetProperty("currencyCode").GetString()!;
        var claimDay = Iso(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2));
        object[] oneLine = [new { categoryId = category, expenseDate = claimDay, amount = 10m, currencyCode = claimCurrency, description = "Probe expense" }];
        var draftClaim = await PostAsync(host, token, "/api/hrm/expense-claims", new { employmentId = lockedEmployment, reimburseVia = "payment_batch", lines = oneLine }, ct);
        var claimMaker = fx.Tenancy.Token(code, user: freeUser); // X3: the probe user decides on it, so somebody else makes and sends it
        var waitingClaim = await PostAsync(host, claimMaker, "/api/hrm/expense-claims", new { employmentId = lockedEmployment, reimburseVia = "payment_batch", lines = oneLine }, ct);
        var waitingId = waitingClaim.GetProperty("id").GetGuid();
        var submitted = await SendAsync(host, claimMaker, HttpMethod.Post, $"/api/hrm/expense-claims/{waitingId}/submit", Json(new { rowVersion = waitingClaim.GetProperty("rowVersion").GetInt64() }), hints: false, ct);
        if (submitted.Status != HttpStatusCode.Accepted)
        {
            throw new InvalidOperationException($"HR probe material expense claim submit: {(int)submitted.Status} {Short(submitted.Body)}");
        }

        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var madeOver = new NpgsqlCommand("update hrm.expense_claims set created_by = $1 where id = $2", c);
            madeOver.Parameters.Add(new NpgsqlParameter { Value = freeUser });
            madeOver.Parameters.Add(new NpgsqlParameter { Value = waitingId });
            await madeOver.ExecuteNonQueryAsync(ct);

            // X3: only whoever the running step asks sets the amounts, so the step asks the probe user about somebody else's request.
            await using var assigned = new NpgsqlCommand("update wf.workflow_tasks t set assignee_user_id = $1, assignee_role_id = null from wf.workflow_instances i where i.id = t.instance_id and i.document_id = $2", c);
            assigned.Parameters.Add(new NpgsqlParameter { Value = BaselineSeed.SystemUserId });
            assigned.Parameters.Add(new NpgsqlParameter { Value = waitingId });
            await assigned.ExecuteNonQueryAsync(ct);
        }

        var waitingLine = (await GetAsync(host, token, $"/api/hrm/expense-claims/{waitingId}/detail", ct)).GetProperty("lines")[0].GetProperty("id").GetGuid();
            // S1.50a: a course, an open session and a planned one, a seat (written directly: the request waits for approvals the probe does not wait for) and a learning record.
        // S1.44a: a grade of the probe's own company for the pay-range endpoints.
        var compGrade = (await PostAsync(host, token, "/api/hrm/grades", new { companyId = org.Company, code = "CG" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe grade" }, rank = 1, defaults = new { } }, ct)).GetProperty("id").GetGuid();
        var course = (await PostAsync(host, token, "/api/hrm/courses", new
        {
            companyId = org.Company, code = "CR" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe course" }, delivery = "classroom", isActive = true,
        }, ct)).GetProperty("id").GetGuid();
        var sessionStart = DateTimeOffset.UtcNow.AddDays(15);
        var session = await PostAsync(host, token, "/api/hrm/learning/sessions", new { courseId = course, startAt = sessionStart, endAt = sessionStart.AddHours(4), capacity = 5 }, ct);
        var sessionId = session.GetProperty("id").GetGuid();
        await OkAsync(host, token, $"/api/hrm/learning/sessions/{sessionId}/open", new { }, ct);
        var plannedSession = (await PostAsync(host, token, "/api/hrm/learning/sessions", new { courseId = course, startAt = sessionStart.AddDays(1), endAt = sessionStart.AddDays(1).AddHours(4), capacity = 5 }, ct)).GetProperty("id").GetGuid();
        var enrolmentId = Guid.CreateVersion7();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var seat = new NpgsqlCommand("insert into hrm.session_enrollments (id, company_id, session_id, employment_id, status, over_budget, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, $3, $4, 'enrolled', false, now(), $5, now(), $5, 1)", c);
            seat.Parameters.Add(new NpgsqlParameter { Value = enrolmentId });
            seat.Parameters.Add(new NpgsqlParameter { Value = org.Company });
            seat.Parameters.Add(new NpgsqlParameter { Value = sessionId });
            seat.Parameters.Add(new NpgsqlParameter { Value = lockedEmployment });
            seat.Parameters.Add(new NpgsqlParameter { Value = freeUser });
            await seat.ExecuteNonQueryAsync(ct);
        }

        var heldSession = Guid.CreateVersion7();
        var heldEnrolment = Guid.CreateVersion7();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var held = new NpgsqlCommand("insert into hrm.course_sessions (id, company_id, course_id, start_at, end_at, status, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, $3, now() - interval '3 hours', now() - interval '1 hour', 'open', now(), $4, now(), $4, 1)", c);
            held.Parameters.Add(new NpgsqlParameter { Value = heldSession });
            held.Parameters.Add(new NpgsqlParameter { Value = org.Company });
            held.Parameters.Add(new NpgsqlParameter { Value = course });
            held.Parameters.Add(new NpgsqlParameter { Value = freeUser });
            await held.ExecuteNonQueryAsync(ct);
            await using var seat = new NpgsqlCommand("insert into hrm.session_enrollments (id, company_id, session_id, employment_id, status, over_budget, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, $3, $4, 'enrolled', false, now(), $5, now(), $5, 1)", c);
            seat.Parameters.Add(new NpgsqlParameter { Value = heldEnrolment });
            seat.Parameters.Add(new NpgsqlParameter { Value = org.Company });
            seat.Parameters.Add(new NpgsqlParameter { Value = heldSession });
            seat.Parameters.Add(new NpgsqlParameter { Value = lockedEmployment });
            seat.Parameters.Add(new NpgsqlParameter { Value = freeUser });
            await seat.ExecuteNonQueryAsync(ct);
            await Recruitment.CareersSupport.ExecAsync(c, "insert into hrm.session_enrollments (id, company_id, session_id, employment_id, status, over_budget, created_at, created_by, updated_at, updated_by, row_version) values ($1, $2, $3, $4, 'completed', false, now(), $5, now(), $5, 1)",
                ct, ProbeOwnSeat(punching.GetProperty("id").GetGuid()), org.Company, heldSession, punching.GetProperty("id").GetGuid(), freeUser);
        }

        var learningRecord = (await PostAsync(host, token, "/api/hrm/learning/records", new { employmentId = lockedEmployment, title = "Probe record", completedOn = Iso(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3)) }, ct)).GetProperty("id").GetGuid();
        // S1.41: a deduction component, a loan policy and type, an employee of a pay group of their own, an approved loan (detail, cancel, payout) and an active one with its ledger and
        // schedule (repayment). The loans are written directly: applying needs approvals the probe does not wait for.
        var loanDeduction = (await PostAsync(host, token, "/api/hrm/pay-components", new
        {
            companyId = org.Company, code = "LD" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe loan deduction" }, kind = "deduction", payslipOrder = 9, isRecurring = false, isOneTimeAllowed = true,
            version = new { validFrom = "2020-01-01", method = "manual", proRataRule = "none", statutoryFlags = new { } },
        }, ct)).GetProperty("id").GetGuid();
        var loanPolicy = await PostAsync(host, token, "/api/hrm/policies", new
        {
            companyId = org.Company, policyType = "loan", code = "LP" + Guid.NewGuid().ToString("N")[..8], name = new { en = "Probe loan policy" },
            parameters = new { maxAmountBasis = "fixed_amount", maxAmount = 1000000, interestMethod = "none", maxInstallments = 12, maxSkips = 2 },
        }, ct);
        var loanPolicyId = loanPolicy.GetProperty("id").GetGuid();
        var loanVersion = loanPolicy.GetProperty("versions")[0];
        await OkAsync(host, token, $"/api/hrm/policy-versions/{loanVersion.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = "2020-01-01", rowVersion = loanVersion.GetProperty("rowVersion").GetInt64() }, ct);
        var loanType = await PostAsync(host, token, "/api/hrm/loan-types", new
        {
            companyId = org.Company, code = "LT" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe loan type" }, kind = "loan", policyId = loanPolicyId, deductionComponentId = loanDeduction,
        }, ct);
        var loanTypeId = loanType.GetProperty("id").GetGuid();
        var loanGroup = (await PostAsync(host, token, "/api/hrm/pay-groups", new { companyId = org.Company, code = "LG" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe loan group" }, frequency = "monthly", taxYearStartMonth = 7 }, ct)).GetProperty("id").GetGuid();
        await PostAsync(host, token, $"/api/hrm/pay-groups/{loanGroup}/periods/generate", new { taxYear = 2024 }, ct);
        var loanPeriods = (await GetAsync(host, token, $"/api/hrm/pay-periods?payGroupId={loanGroup}&limit=50", ct)).GetProperty("items").EnumerateArray()
            .OrderBy(x => x.GetProperty("startDate").GetString(), StringComparer.Ordinal).Select(x => x.GetProperty("id").GetGuid()).ToList();
        var loanEmployment = (await PostAsync(host, token, "/api/hrm/employments", new
        {
            person = new { firstName = "Loaner" + Guid.NewGuid().ToString("N")[..8], gender = "unspecified" }, companyId = org.Company, employeeType = "permanent", joiningDate = "2024-01-01",
            assignment = new { orgUnitId = org.OrgUnit, branchId = org.Branch, title = "Probe officer", payGroupId = loanGroup },
        }, ct)).GetProperty("employment").GetProperty("id").GetGuid();
        var loanApproved = Guid.CreateVersion7();
        var loanActive = Guid.CreateVersion7();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            async Task Exec(string sql, params object[] values)
            {
                await using var command = new NpgsqlCommand(sql, c);
                foreach (var value in values)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                await command.ExecuteNonQueryAsync(ct);
            }

            var by = BaselineSeed.SystemUserId;
            foreach (var (id, active, borrower) in new[] { (loanApproved, false, loanEmployment), (loanActive, true, loanEmployment), (ProbeOwnLoan(punching.GetProperty("id").GetGuid()), true, punching.GetProperty("id").GetGuid()) })
            {
                await Exec("""
                    insert into hrm.loans (id, company_id, loan_no, employment_id, loan_type_id, principal, currency_code, interest_rate, installments, interest_method, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, $5, 5000, 'PKR', 0, 2, 'none', 'applied', now(), $6, now(), $6, 1)
                    """, id, org.Company, "PL-" + id.ToString("N")[^10..], borrower, loanTypeId, by);
                await Exec("update hrm.loans set status = 'approved' where id = $1", id);
                if (!active)
                {
                    continue;
                }

                await Exec("update hrm.loans set status = 'active', disbursed_on = '2025-01-01' where id = $1", id);
                await Exec("""
                    insert into hrm.loan_transactions (id, company_id, loan_id, kind, amount, txn_date, source_type, source_id, reference, created_at, created_by)
                    values ($1, $2, $3, 'disbursement', 5000, '2025-01-01', 'hrm.loans', $3, 'PROBE', now(), $4)
                    """, Guid.CreateVersion7(), org.Company, id, by);
                for (var seq = 1; seq <= 2; seq++)
                {
                    await Exec("""
                        insert into hrm.loan_installments (id, company_id, loan_id, seq, pay_period_id, principal_amount, interest_amount, status, created_at, created_by, updated_at, updated_by, row_version)
                        values ($1, $2, $3, $4, $5, 2500, 0, 'scheduled', now(), $6, now(), $6, 1)
                        """, seq == 1 ? ProbeInstallment(id) : Guid.CreateVersion7(), org.Company, id, seq, loanPeriods[seq], by);
                }
            }
        }

        // S1.75d: a card statement with an empty one, an unmatched line that fits the waiting claim line, one to ignore and one already matched (written directly: the import is an HR service with a body of its own).
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            async Task Exec(string sql, params object[] values)
            {
                await using var command = new NpgsqlCommand(sql, c);
                foreach (var value in values)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                await command.ExecuteNonQueryAsync(ct);
            }

            var by = BaselineSeed.SystemUserId;
            foreach (var (tag, lines) in new[] { ("stmt", 3), ("empty", 0) })
            {
                await Exec("""
                    insert into hrm.card_statements (id, company_id, statement_ref, currency_code, paid_by, line_count, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, 'employee', $5, now(), $6, now(), $6, 1)
                    """, ProbeCard(waitingId, tag), org.Company, "PS-" + tag + "-" + waitingId.ToString("N")[^8..], claimCurrency, lines, by);
            }

            foreach (var (tag, amount, matched) in new[] { ("match", 10m, false), ("ignore", 11m, false), ("unmatch", 12m, true) })
            {
                await Exec("""
                    insert into hrm.card_statement_lines (id, company_id, statement_id, txn_date, amount, currency_code, match_status, match_method, claim_line_id, matched_at, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, now(), $11, now(), $11, 1)
                    """, ProbeCard(waitingId, tag), org.Company, ProbeCard(waitingId, "stmt"), DateOnly.Parse(claimDay, System.Globalization.CultureInfo.InvariantCulture), amount, claimCurrency,
                    matched ? "matched" : "unmatched", matched ? "manual" : DBNull.Value, matched ? Guid.CreateVersion7() : DBNull.Value, matched ? DateTimeOffset.UtcNow : DBNull.Value, by);
            }

            // Travel requests of the waiting claim's person, one in each state an action needs; made by somebody else, so the probe user is no party to them (FR-XM-32).
            foreach (var (tag, status) in new[] { ("trip-draft", "draft"), ("trip-submit", "draft"), ("trip-cancel", "draft"), ("trip-waiting", "submitted"), ("trip-paid", "approved"), ("trip-close", "approved"), ("trip-owed", "approved") })
            {
                await Exec("""
                    insert into hrm.travel_requests (id, company_id, request_no, employment_id, purpose, start_date, end_date, currency_code, estimated_cost, advance_requested, advance_approved, status,
                                                     created_at, created_by, updated_at, updated_by, row_version)
                    select $1, c.company_id, $2, c.employment_id, 'Probe', '2025-01-02', '2025-01-03', c.currency_code, 10, 5, case when $3 = 'approved' then 5 end, $3, now(), $4, now(), $4, 1
                    from hrm.expense_claims c where c.id = $5
                    """, ProbeCard(waitingId, tag), tag + "-" + waitingId.ToString("N")[^8..], status, Guid.CreateVersion7(), waitingId);
            }

            await Exec("""
                insert into hrm.travel_advance_entries (id, company_id, request_id, kind, amount, entry_date, reference, created_at, created_by)
                select $1, company_id, id, 'paid', 5, '2025-01-02', 'Probe', now(), $2 from hrm.travel_requests where id = $3
                """, Guid.CreateVersion7(), Guid.CreateVersion7(), ProbeCard(waitingId, "trip-owed"));

            // X3: the trip that waits asks the probe user (its advance is set by whoever the running step asks).
            var tripInstance = Guid.CreateVersion7();
            await Exec("""
                insert into wf.workflow_instances (id, company_id, version_id, document_type, document_id, requester_user_id, started_at, context, status, subject_user_ids, created_at, created_by, updated_at, updated_by)
                values ($1, $2, (select active_version_id from wf.workflow_definitions where code = 'hrm.travel_request'), 'hrm.travel_request', $3, $5, now(), '{}'::jsonb, 'running', '{}'::uuid[], now(), $4, now(), $4)
                """, tripInstance, org.Company, ProbeCard(waitingId, "trip-waiting"), by, freeUser);
            await Exec("""
                insert into wf.workflow_tasks (id, instance_id, step_key, assignee_user_id, status, escalation_level, created_at, created_by, updated_at, updated_by)
                values ($1, $2, 'manager', $3, 'pending', 0, now(), $3, now(), $3)
                """, Guid.CreateVersion7(), tripInstance, by);

            // X3 (R-3355): an approved claim of the same person that waits for a salary, with its payroll input; the probe gives it another way of payment.
            var movedClaim = ProbeCard(waitingId, "claim-moved");
            var movedInput = ProbeCard(waitingId, "claim-moved-input");
            await Exec("""
                insert into hrm.pay_inputs (id, company_id, employment_id, pay_period_id, component_id, amount, currency_code, source_type, source_id, status, created_at, created_by, updated_at, updated_by, row_version)
                select $1, company_id, employment_id, $2, $3, 10, currency_code, 'expense_claim', $4, 'pending', now(), $5, now(), $5, 1 from hrm.expense_claims where id = $6
                """, movedInput, runPeriod, oneTime, movedClaim, by, waitingId);
            await Exec("""
                insert into hrm.expense_claims select (jsonb_populate_record(w, jsonb_build_object('id', $1::uuid, 'claim_no', 'PM-' || right(replace($1::uuid::text, '-', ''), 8), 'status', 'approved', 'reimburse_via', 'payroll',
                    'payment_status', 'pending', 'approved_total', 10, 'pay_input_id', $2::uuid, 'pay_period_id', $3::uuid, 'workflow_instance_id', null))).* from hrm.expense_claims w where w.id = $4
                """, movedClaim, movedInput, runPeriod, waitingId);
        }

        // S1.24a: five vault entries (read, submit, verify, reject, remove; the first has no file, the others a clean sensitive PDF where the action needs one) and a type of the customer's own.
        var docs = Enumerable.Range(0, 5).Select(_ => Guid.CreateVersion7()).ToArray();
        // S1.24b: letters written directly (making one needs the template service), one for each action that changes a letter.
        // S1.26a: two service requests written directly: one of another employment for HR's queue to take up, one of the probe user's own employment for them to cancel.
        Guid svcHandle = Guid.CreateVersion7(), svcCancel = Guid.CreateVersion7();
        var letters = Enumerable.Range(0, 6).Select(_ => Guid.CreateVersion7()).ToArray();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            async Task Exec(string sql, params object[] values)
            {
                await using var command = new NpgsqlCommand(sql, c);
                foreach (var value in values)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                await command.ExecuteNonQueryAsync(ct);
            }

            var by = BaselineSeed.SystemUserId;
            for (var i = 0; i < docs.Length; i++)
            {
                var needsFile = i is 2 or 3;
                var file = Guid.CreateVersion7();
                if (needsFile)
                {
                    await Exec("""
                        insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, created_at, created_by, updated_at, updated_by, row_version)
                        values ($1, $2, 'hrm.employee_documents', $3, 'probe.pdf', 'application/pdf', 100, 'probe', 'probe/' || $1::text, 1, true, 'clean', now(), $4, now(), $4, 1)
                        """, file, org.Company, docs[i], by);
                }
                else if (i == 1)
                {
                    await Exec("""
                        insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, created_at, created_by, updated_at, updated_by, row_version)
                        values ($1, $2, 'hrm.employee_documents', $3, 'probe.pdf', 'application/pdf', 100, 'probe', 'probe/' || $1::text, 1, true, 'clean', now(), $4, now(), $4, 1)
                        """, file, org.Company, docs[i], by);
                }

                await Exec("""
                    insert into hrm.employee_documents (id, company_id, employment_id, document_type, file_id, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, 'degree', $4, $5, now(), $6, now(), $6, 1)
                    """, docs[i], org.Company, employment, needsFile ? file : DBNull.Value, needsFile ? "submitted" : "requested", by);
            }

            for (var i = 0; i < letters.Length; i++)
            {
                await Exec("""
                    insert into hrm.employee_letters (id, company_id, letter_no, employment_id, template_id, letter_type, language, data, contains_salary, status, created_at, created_by, updated_at, updated_by, row_version)
                    select $1, $2, case when $5 then 'PROBE-' || $1::text else 'DRAFT-' || $1::text end, $3, (select id from doc.templates where code = 'letter_experience' and language = 'en'), 'experience', 'en', '{"company":{"name":"Probe Co"},"employee":{"full_name":"Probe Person","employee_no":"P-1","designation":"Officer","unit":"Unit","joining_date":"2025-01-01"}}'::jsonb, false,
                           'draft', now(), $4, now(), $4, 1
                    """, letters[i], org.Company, i == 4 ? punching.GetProperty("id").GetGuid() : employment, by, i == 4); // only the one to accept is the probe user's own: nobody works on a letter about themselves (R-3524)
                if (i == 4)
                {
                    await Exec("update hrm.employee_letters set status = 'issued', issued_at = now() where id = $1", letters[i]);
                }
            }

            foreach (var (svc, svcEmployment) in new[] { (svcHandle, employment), (svcCancel, punching.GetProperty("id").GetGuid()) })
            {
                await Exec("""
                    insert into hrm.service_requests (id, company_id, request_no, employment_id, kind, details, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, 'PROBE-' || $1::text, $3, 'other', '{"note":"Probe request"}'::jsonb, 'submitted', now(), $4, now(), $4, 1)
                    """, svc, org.Company, svcEmployment, by);
            }
        }

        // S1.24c: six policy publications written directly (the file is stored by the service in real life): four published (read, withdraw, new version, acknowledge) and two drafts (change, publish).
        var pubs = Enumerable.Range(0, 6).Select(_ => Guid.CreateVersion7()).ToArray();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            async Task Exec(string sql, params object[] values)
            {
                await using var command = new NpgsqlCommand(sql, c);
                foreach (var value in values)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                await command.ExecuteNonQueryAsync(ct);
            }

            var by = BaselineSeed.SystemUserId;
            for (var i = 0; i < pubs.Length; i++)
            {
                await Exec("""
                    insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, 'hrm.policy_publications', $1, 'probe.pdf', 'application/pdf', 100, 'probe', 'probe/' || $1::text, 1, false, 'clean', now(), $3, now(), $3, 1)
                    """, pubs[i], org.Company, by);
                await Exec("""
                    insert into hrm.policy_publications (id, company_id, policy_code, title_i18n, version, file_id, audience_rule, requires_ack, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, 'probe-' || right($1::text, 12), '{"en":"Probe policy"}'::jsonb, 1, $1, '{"conditions":[]}'::jsonb, true, 'draft', now(), $3, now(), $3, 1)
                    """, pubs[i], org.Company, by);
                if (i < 4)
                {
                    await Exec("update hrm.policy_publications set status = 'published', published_at = now() where id = $1", pubs[i]);
                }
            }

            // The caller of the positive control (the system user, linked to the first employment) is in the audience of the publication it accepts.
            await Exec("""
                insert into hrm.policy_audience (id, company_id, publication_id, employment_id, added_on, reminders_sent, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, current_date, 0, now(), $5, now(), $5, 1)
                """, Guid.CreateVersion7(), org.Company, pubs[3], punching.GetProperty("id").GetGuid(), by);
        }

        // A letter type that proposes a letter for the first employment's first event, so the "from an event" endpoint has a positive control.
        Guid letterEvent;
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var find = new NpgsqlCommand("select id, kind from hrm.employment_events where employment_id = $1 order by created_at limit 1", c);
            find.Parameters.Add(new NpgsqlParameter { Value = employment });
            await using var reader = await find.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            letterEvent = reader.GetGuid(0);
            var eventKind = reader.GetString(1);
            await reader.CloseAsync();
            var offer = (await GetAsync(host, token, "/api/hrm/letter-types", ct)).GetProperty("items").EnumerateArray().Single(t => t.GetProperty("code").GetString() == "offer");
            await PutAsync(host, token, "/api/hrm/letter-types/offer", new { eventKinds = new[] { eventKind }, rowVersion = offer.GetProperty("rowVersion").GetInt64() }, ct);
        }

        var letterTypeCode = "probe" + Guid.NewGuid().ToString("N")[..10];
        var letterType = (await PostAsync(host, token, "/api/hrm/letter-types", new { code = letterTypeCode, label = new { en = "Probe own letter type" }, needsApproval = false }, ct))
            .GetProperty("items").EnumerateArray().Single(t => t.GetProperty("code").GetString() == letterTypeCode);
        // S1.25a: two templates (one to change, one to retire), the probe's own employment with a checklist and its tasks to claim, finish and mark not applicable,
        // a task of another person's checklist for HR to waive and a checklist to cancel (offboarding ones are written directly: a separation makes them in S1.25b).
        string TemplateBody(string name) => Json(new
        {
            companyId = org.Company, code = "CK" + Guid.NewGuid().ToString("N")[..8], kind = "onboarding", name = new { en = name }, appliesRule = new { conditions = Array.Empty<object>() },
            items = new[] { new { title = new { en = "Sign the joining form" }, ownerKind = "employee", dueOffsetDays = 0, isClearance = false } },
        });
        var ckTemplate = await PostAsync(host, token, "/api/hrm/checklist-setup/templates", JsonSerializer.Deserialize<object>(TemplateBody("Probe checklist"))!, ct);
        var ckRetire = await PostAsync(host, token, "/api/hrm/checklist-setup/templates", JsonSerializer.Deserialize<object>(TemplateBody("Probe checklist to retire"))!, ct);
        var ckEmployment = punching.GetProperty("id").GetGuid(); // the employment linked to the probe's own user: its employee-owned tasks are the probe's
        Guid ckChecklist = Guid.CreateVersion7(), ckCancel = Guid.CreateVersion7(), ckOther = Guid.CreateVersion7(), ckClaim = Guid.CreateVersion7(), ckDone = Guid.CreateVersion7(), ckNa = Guid.CreateVersion7(), ckWaive = Guid.CreateVersion7(), ckCancelItem = Guid.CreateVersion7();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            async Task Exec(string sql, params object[] values)
            {
                await using var command = new NpgsqlCommand(sql, c);
                foreach (var value in values)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                await command.ExecuteNonQueryAsync(ct);
            }

            var by = BaselineSeed.SystemUserId;
            var templateId = ckTemplate.GetProperty("id").GetGuid();
            foreach (var (id, ckOwner, kind) in new[] { (ckChecklist, ckEmployment, "onboarding"), (ckOther, loanEmployment, "offboarding"), (ckCancel, loanEmployment, "offboarding") })
            {
                await Exec("""
                    insert into hrm.checklists (id, company_id, employment_id, template_id, kind, status, anchor_date, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, $5, 'open', current_date, now(), $6, now(), $6, 1)
                    """, id, org.Company, ckOwner, templateId, kind, by);
            }

            // S1.73b: an active buddy of the unlinked employment, so the end route's positive control has one to end.
            await Exec("""
                insert into hrm.onboarding_buddies (id, company_id, employment_id, buddy_employment_id, assigned_on, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, current_date, 'active', now(), $5, now(), $5, 1)
                """, Guid.CreateVersion7(), org.Company, second.GetProperty("id").GetGuid(), employment, by);
            var templateItem = ckTemplate.GetProperty("items")[0].GetProperty("id").GetGuid();
            foreach (var (id, checklist, owner, kind) in new (Guid, Guid, Guid?, string)[] { (ckClaim, ckChecklist, null, "employee"), (ckDone, ckChecklist, by, "employee"), (ckNa, ckChecklist, by, "employee"), (ckWaive, ckOther, null, "hr"), (ckCancelItem, ckCancel, null, "hr") })
            {
                await Exec("""
                    insert into hrm.checklist_items (id, checklist_id, template_item_id, owner_user_id, owner_kind, title_i18n, seq, due_date, is_clearance, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, $5, '{"en":"Probe task"}'::jsonb, 10, current_date, false, 'pending', now(), $6, now(), $6, 1)
                    """, id, checklist, templateItem, owner is { } o ? o : DBNull.Value, kind, by);
            }
        }

        // S1.46a: two obligations (one to change, one to retire; the first has tasks from the moment it is made), a clean proof file for the first task and two register templates.
        var cplObligation = await PostAsync(host, token, "/api/hrm/compliance/obligations", CplObligationBody(org.Company, "CPL" + Guid.NewGuid().ToString("N")[..8], null), ct);
        var cplRetire = await PostAsync(host, token, "/api/hrm/compliance/obligations", CplObligationBody(org.Company, "CPL" + Guid.NewGuid().ToString("N")[..8], null), ct);
        var cplTasks = (await GetAsync(host, token, $"/api/hrm/compliance/tasks?obligationId={cplObligation.GetProperty("id").GetGuid()}", ct)).GetProperty("items").EnumerateArray().Take(3).Select(t => t.Clone()).ToList();
        var cplTemplate = await PostAsync(host, token, "/api/hrm/compliance/templates", CplTemplateBody(org.Company, "CPL" + Guid.NewGuid().ToString("N")[..8], null), ct);
        // S1.50b: a rule that matches everyone (it makes a required-training item per current employee at once), a second rule to switch off, and two items (one to read, one to waive).
        var trainingRule = await PostAsync(host, token, "/api/hrm/learning/training-rules", new { companyId = org.Company, courseId = course, appliesRule = UnitRule(org.OrgUnit), dueWithinDays = 30 }, ct);
        var trainingRuleOff = await PostAsync(host, token, "/api/hrm/learning/training-rules", new { companyId = org.Company, courseId = course, appliesRule = UnitRule(org.OrgUnit), dueWithinDays = 60 }, ct);
        var trainingItems = (await GetAsync(host, token, $"/api/hrm/learning/requirements?ruleId={trainingRule.GetProperty("id").GetGuid()}", ct)).GetProperty("requirements");
        // FR-XM-32: the probe's administrator may not waive their own item, so the pair excludes every item that belongs to the administrator.
        var ownItems = new HashSet<Guid>();
        try
        {
            ownItems = (await GetAsync(host, token, $"/api/hrm/learning/my/requirements", ct)).GetProperty("requirements").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToHashSet();
        }
        catch (Exception)
        {
            // the administrator may have no employment of their own: then no item is theirs
        }

        // S1.50b item 7: two bonds for the probe's unlinked employment (one to read, one to ask a waiver for; the waiver is never decided here).
        var bondBody = new { employmentId = second.GetProperty("id").GetGuid(), amount = 100m, currencyCode = "TST", obligationFrom = "2030-01-01", obligationUntil = "2030-12-31", recoveryRule = "pro_rata" };
        var bondRead = await PostAsync(host, token, "/api/hrm/learning/bonds", bondBody, ct);
        var bondWaive = await PostAsync(host, token, "/api/hrm/learning/bonds", bondBody, ct);
        var trainingPair = trainingItems.EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).Where(id => !ownItems.Contains(id)).Take(2).ToArray();
        var cplTemplateRetire = await PostAsync(host, token, "/api/hrm/compliance/templates", CplTemplateBody(org.Company, "CPL" + Guid.NewGuid().ToString("N")[..8], null), ct);
        var cplProof = Guid.CreateVersion7();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var command = new NpgsqlCommand("""
                insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, is_sensitive, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 'hrm.compliance_tasks', $3, 'probe.pdf', 'application/pdf', 100, 'probe', 'probe/' || $1::text, 1, true, 'clean', now(), $4, now(), $4, 1)
                """, c);
            foreach (var value in new object[] { cplProof, org.Company, cplTasks[0].GetProperty("id").GetGuid(), BaselineSeed.SystemUserId })
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            await command.ExecuteNonQueryAsync(ct);
        }

        var docTypeCode = "probe" + Guid.NewGuid().ToString("N")[..10];
        var docType = (await PostAsync(host, token, "/api/hrm/document-types", new { code = docTypeCode, labelEn = "Probe own type", category = "other", expires = false, fieldClass = "personal", hrOnly = false }, ct))
            .GetProperty("items").EnumerateArray().Single(t => t.GetProperty("code").GetString() == docTypeCode);
        // S1.48: a form with a draft version, a form with a published version (no mandatory block) and a draft response on it.
        var draftForm = await PostAsync(host, token, "/api/hrm/forms", new { companyId = org.Company, code = "FD" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe draft form" }, purpose = "custom" }, ct);
        var draftFormId = draftForm.GetProperty("id").GetGuid();
        var draftVersion = (await GetAsync(host, token, $"/api/hrm/forms/{draftFormId}/detail", ct)).GetProperty("versions")[0];
        await PutAsync(host, token, $"/api/hrm/form-versions/{draftVersion.GetProperty("id").GetGuid()}/schema", new { schema = FormSchema, rowVersion = draftVersion.GetProperty("rowVersion").GetInt64() }, ct);
        var draftVersionRow = (await GetAsync(host, token, $"/api/hrm/forms/{draftFormId}/detail", ct)).GetProperty("versions")[0].GetProperty("rowVersion").GetInt64();
        var activeForm = await PostAsync(host, token, "/api/hrm/forms", new { companyId = org.Company, code = "FA" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe active form" }, purpose = "custom" }, ct);
        var activeFormId = activeForm.GetProperty("id").GetGuid();
        var activeDraft = (await GetAsync(host, token, $"/api/hrm/forms/{activeFormId}/detail", ct)).GetProperty("versions")[0];
        var activeVersionId = activeDraft.GetProperty("id").GetGuid();
        await PutAsync(host, token, $"/api/hrm/form-versions/{activeVersionId}/schema", new { schema = FormSchema, rowVersion = activeDraft.GetProperty("rowVersion").GetInt64() }, ct);
        await OkAsync(host, token, $"/api/hrm/form-versions/{activeVersionId}/publish", new { }, ct);
        var formResponse = await PostAsync(host, token, "/api/hrm/form-responses", new { formVersionId = activeVersionId, subjectEmploymentId = loanEmployment, respondentEmploymentId = loanEmployment, contextType = "review", contextId = Guid.CreateVersion7() }, ct);

        // S1.49a: a cycle of everyone in the company, opened, with a draft goal and an approved one (approved directly: the route waits for approvals the probe does not wait for), and a second, draft cycle.
        var appraisal = await PostAsync(host, token, "/api/hrm/forms", new { companyId = org.Company, code = "FP" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe appraisal" }, purpose = "appraisal" }, ct);
        var appraisalId = appraisal.GetProperty("id").GetGuid();
        var appraisalDraft = (await GetAsync(host, token, $"/api/hrm/forms/{appraisalId}/detail", ct)).GetProperty("versions")[0];
        await PutAsync(host, token, $"/api/hrm/form-versions/{appraisalDraft.GetProperty("id").GetGuid()}/schema", new { schema = FormSchema, rowVersion = appraisalDraft.GetProperty("rowVersion").GetInt64() }, ct);
        await OkAsync(host, token, $"/api/hrm/form-versions/{appraisalDraft.GetProperty("id").GetGuid()}/publish", new { }, ct);
        object cycleBody(string name) => new
        {
            companyId = org.Company, name, cycleType = "annual", periodStart = "2026-01-01", periodEnd = "2026-12-31", formId = appraisalId, eligibilityRule = new { conditions = new[] { new { attribute = "employee_type", @operator = "equals", values = new[] { "nobody_has_this_type" } } } },
            phases = new { goal_setting = "2026-01-31", self_review = "2026-11-30", manager_review = "2026-12-10", calibration_input = "2026-12-15", sign_off = "2026-12-31" }, reviewTypes = new[] { "self", "manager" },
        };
        var perfEmployment = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Perf"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        var perfOther = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "PerfTwo"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        var cycle = await PostAsync(host, token, "/api/hrm/performance/cycles", cycleBody("Probe open cycle"), ct);
        var cycleId = cycle.GetProperty("id").GetGuid();
        // The rule matches nobody (the shared customer holds hundreds of employments by now): the two people are added by name.
        await PostAsync(host, token, $"/api/hrm/performance/cycles/{cycleId}/participants", new { employmentId = perfEmployment, reason = "Probe" }, ct);
        await PostAsync(host, token, $"/api/hrm/performance/cycles/{cycleId}/participants", new { employmentId = perfOther, reason = "Probe" }, ct);
        await OkAsync(host, token, $"/api/hrm/performance/cycles/{cycleId}/open", new { }, ct);
        var draftCycle = await PostAsync(host, token, "/api/hrm/performance/cycles", cycleBody("Probe draft cycle"), ct);
        var draftCycleId = draftCycle.GetProperty("id").GetGuid();
        await PostAsync(host, token, $"/api/hrm/performance/cycles/{draftCycleId}/participants", new { employmentId = perfEmployment, reason = "Probe" }, ct);
        var participants = (await GetAsync(host, token, $"/api/hrm/performance/cycles/{cycleId}/participants", ct)).GetProperty("items");
        var participant = participants.EnumerateArray().First(p => p.GetProperty("employmentId").GetGuid() == perfEmployment);
        var excludedParticipant = participants.EnumerateArray().First(p => p.GetProperty("employmentId").GetGuid() == perfOther).GetProperty("id").GetGuid();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var left = new NpgsqlCommand("update hrm.review_participants set status = 'excluded', reason = 'Probe' where id = $1", c);
            left.Parameters.Add(new NpgsqlParameter { Value = excludedParticipant });
            await left.ExecuteNonQueryAsync(ct);
        }

        // S1.25b: four more hires. One takes a recorded exit (the probe's POST); three have an accepted separation written directly (one to read, one to withdraw, one for exit data and a letter;
        // the approval route is not waited for); the fourth has an open probation to propose the outcome of.
        async Task<Guid> SepHireAsync(string name) => (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, name), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        var sepNew = await SepHireAsync("SepNew");
        var sepReadEmployment = await SepHireAsync("SepRead");
        var sepReverseEmployment = await SepHireAsync("SepRev");
        var sepExitEmployment = await SepHireAsync("SepExit");
        var sepProbationEmployment = await SepHireAsync("SepProb");
        Guid sepRead = Guid.CreateVersion7(), sepReverse = Guid.CreateVersion7(), sepExit = Guid.CreateVersion7(), sepProbation;
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            foreach (var (id, sepOf) in new[] { (sepRead, sepReadEmployment), (sepReverse, sepReverseEmployment), (sepExit, sepExitEmployment) })
            {
                await using var insert = new NpgsqlCommand("""
                    insert into hrm.separations (id, company_id, employment_id, kind, submitted_on, notice_period_days, last_working_day, status, accepted_at, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, 'retirement', current_date, 0, current_date + 30, 'accepted', now(), now(), $4, now(), $4, 1)
                    """, c);
                foreach (var value in new object[] { id, org.Company, sepOf, BaselineSeed.SystemUserId })
                {
                    insert.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                await insert.ExecuteNonQueryAsync(ct);
            }

            await using var find = new NpgsqlCommand("select id from hrm.probation_records where employment_id = $1 and status in ('in_progress', 'extended')", c);
            find.Parameters.Add(new NpgsqlParameter { Value = sepProbationEmployment });
            sepProbation = (Guid)(await find.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("HR probe material: the hire has no probation (the policy comes first)"));
        }

        var lateEmployment = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "Late"), ct)).GetProperty("employment").GetProperty("id").GetGuid(); // hired after the cycle's participants were generated
        object goalBody(string title, decimal weight) => new { cycleId, ownerEmploymentId = perfEmployment, framework = "kpi", title, weight, target = new { value = 10, unit = "u", direction = "higher" } };
        var draftGoal = await PostAsync(host, token, "/api/hrm/performance/goals", goalBody("Probe draft goal", 0.3m), ct);
        var agreedGoal = await PostAsync(host, token, "/api/hrm/performance/goals", goalBody("Probe agreed goal", 0.4m), ct);
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            await using var agree = new NpgsqlCommand("update hrm.goals set status = 'agreed', approved_at = now() where id = $1", c);
            agree.Parameters.Add(new NpgsqlParameter { Value = agreedGoal.GetProperty("id").GetGuid() });
            await agree.ExecuteNonQueryAsync(ct);
        }

        // S1.49b: a review cycle in progress with its own form (a note and a weighted competency, nothing mandatory). The probe's own user (linked to the third employment, "punching") is the reviewer of a pending
        // peer review (its form is opened once so the answer exists) and of a manager review already answered for another person; a second assignment waits to be cancelled and a third is a peer proposed by the
        // employee (written directly); the probe's user is also the person of a participant whose review is signed off (written directly: the approval route is not waited for), to acknowledge.
        var rvForm = await PostAsync(host, token, "/api/hrm/forms", new { companyId = org.Company, code = "RV" + Guid.NewGuid().ToString("N")[..8], nameI18n = new { en = "Probe review form" }, purpose = "appraisal" }, ct);
        var rvFormId = rvForm.GetProperty("id").GetGuid();
        var rvDraft = (await GetAsync(host, token, $"/api/hrm/forms/{rvFormId}/detail", ct)).GetProperty("versions")[0];
        var rvVersion = rvDraft.GetProperty("id").GetGuid();
        await PutAsync(host, token, $"/api/hrm/form-versions/{rvVersion}/schema", new { schema = ReviewFormSchema, rowVersion = rvDraft.GetProperty("rowVersion").GetInt64() }, ct);
        await OkAsync(host, token, $"/api/hrm/form-versions/{rvVersion}/publish", new { }, ct);
        var rvCycleMade = await PostAsync(host, token, "/api/hrm/performance/cycles", new
        {
            companyId = org.Company, name = "Probe review cycle", cycleType = "annual", periodStart = "2026-01-01", periodEnd = "2026-12-31", formId = rvFormId,
            eligibilityRule = NobodyRule,
            phases = new { goal_setting = "2026-01-31", self_review = "2026-11-30", manager_review = "2026-12-10", calibration_input = "2026-12-15", sign_off = "2026-12-31" }, reviewTypes = AllReviewTypes,
        }, ct);
        var rvCycle = rvCycleMade.GetProperty("id").GetGuid();
        var punchingId = punching.GetProperty("id").GetGuid();
        var rvA = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "RvA"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        var rvB = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "RvB"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        var rvSub = (await PostAsync(host, token, "/api/hrm/employments", HireBody(org, "RvSub"), ct)).GetProperty("employment").GetProperty("id").GetGuid();
        foreach (var named in new[] { perfEmployment, rvSub })
        {
            await PostAsync(host, token, $"/api/hrm/performance/cycles/{rvCycle}/participants", new { employmentId = named, reason = "Probe" }, ct);
        }

        await OkAsync(host, token, $"/api/hrm/performance/cycles/{rvCycle}/open", new { }, ct);
        await OkAsync(host, token, $"/api/hrm/performance/cycles/{rvCycle}/advance", new { }, ct);
        var rvParticipants = (await GetAsync(host, token, $"/api/hrm/performance/cycles/{rvCycle}/participants", ct)).GetProperty("items").EnumerateArray().ToList();
        Guid RvParticipantOf(Guid employmentOf) => rvParticipants.First(x => x.GetProperty("employmentId").GetGuid() == employmentOf).GetProperty("id").GetGuid();
        var rvParticipant = RvParticipantOf(perfEmployment);
        var rvSignParticipant = RvParticipantOf(rvSub);
        var rvRater = (await PostAsync(host, token, $"/api/hrm/performance/participants/{rvParticipant}/assignments", new { reviewType = "peer", reviewerEmploymentId = punchingId }, ct)).GetProperty("id").GetGuid();
        var rvCancel = (await PostAsync(host, token, $"/api/hrm/performance/participants/{rvParticipant}/assignments", new { reviewType = "peer", reviewerEmploymentId = rvA }, ct)).GetProperty("id").GetGuid();
        var rvOpened = await SendAsync(host, token, HttpMethod.Get, $"/api/hrm/performance/assignments/{rvRater}/form", null, hints: false, ct);
        if (rvOpened.Status != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"HR probe material review form: {(int)rvOpened.Status} {Short(rvOpened.Body)}");
        }

        var rvProposed = Guid.CreateVersion7();
        var rvSigned = Guid.CreateVersion7();
        var rvManagerAssignment = Guid.CreateVersion7();
        var rvResponse = Guid.CreateVersion7();
        await using (var c = await fx.OpenAdminAsync(code, ct))
        {
            async Task RunAsync(string sql, params object[] values)
            {
                await using var command = new NpgsqlCommand(sql, c);
                foreach (var value in values)
                {
                    command.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                await command.ExecuteNonQueryAsync(ct);
            }

            await RunAsync("""
                insert into hrm.review_assignments (id, company_id, participant_id, reviewer_employment_id, review_type, is_anonymous, subject_employment_id, source, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, 'peer', true, $5, 'employee', 'proposed', now(), $6, now(), $6, 1)
                """, rvProposed, org.Company, rvParticipant, rvB, perfEmployment, BaselineSeed.SystemUserId);
            await RunAsync("update hrm.review_assignments set status = 'proposed', source = 'employee', row_version = row_version + 1 where id = $1", rvCancel);
            await RunAsync("""
                insert into hrm.form_responses (id, company_id, form_version_id, subject_employment_id, respondent_employment_id, context_type, context_id, answers, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, $5, 'review', $6, '{}'::jsonb, 'draft', now(), $7, now(), $7, 1)
                """, rvResponse, org.Company, rvVersion, rvSub, punchingId, rvManagerAssignment, BaselineSeed.SystemUserId);
            await RunAsync("update hrm.form_responses set status = 'submitted', score = 4, submitted_at = now(), row_version = 2 where id = $1", rvResponse);
            await RunAsync("""
                insert into hrm.review_assignments (id, company_id, participant_id, reviewer_employment_id, review_type, is_anonymous, form_response_id, subject_employment_id, source, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, 'manager', false, $5, $6, 'system', 'submitted', now(), $7, now(), $7, 1)
                """, rvManagerAssignment, org.Company, rvSignParticipant, punchingId, rvResponse, rvSub, BaselineSeed.SystemUserId);
            await RunAsync("""
                insert into hrm.review_participants (id, company_id, cycle_id, employment_id, status, final_rating, final_score, signed_off_at, source, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, 'signed_off', '4', 4, now(), 'manual', now(), $5, now(), $5, 1)
                """, rvSigned, org.Company, rvCycle, punchingId, BaselineSeed.SystemUserId);
        }

        return new Material(person, created.GetProperty("rowVersion").GetInt64(), into, identifier.Id, identifier.Version, contact.Id, contact.Version,
            address.Id, address.Version, relation.Id, relation.Version, qualification.Id, qualification.Version,
            match.GetProperty("id").GetGuid(), match.GetProperty("rowVersion").GetInt64(), created.GetProperty("personNo").GetString()!,
            org, employment, linkedVersion, second.GetProperty("id").GetGuid(), second.GetProperty("rowVersion").GetInt64(), freeUser,
            to, former, contract.GetProperty("id").GetGuid(), contract.GetProperty("rowVersion").GetInt64(), probation.GetProperty("rowVersion").GetInt64(),
            account, registration.GetProperty("id").GetGuid(), registration.GetProperty("rowVersion").GetInt64(),
            position.GetProperty("id").GetGuid(), position.GetProperty("rowVersion").GetInt64(),
            policyId, policyVersion, draftPolicy.GetProperty("id").GetGuid(), draftPolicy.GetProperty("rowVersion").GetInt64(), draft.GetProperty("id").GetGuid(), draft.GetProperty("rowVersion").GetInt64(), setFrom,
            punching.GetProperty("id").GetGuid(), location, shown.GetProperty("code").GetString()!, badge,
            groupId, group.GetProperty("rowVersion").GetInt64(), period.GetProperty("id").GetGuid(), period.GetProperty("rowVersion").GetInt64(), period.GetProperty("cutOffDate").GetString()!,
            shift.GetProperty("id").GetGuid(), shift.GetProperty("rowVersion").GetInt64(), roster.GetProperty("id").GetGuid(), roster.GetProperty("rowVersion").GetInt64(),
            component.GetProperty("id").GetGuid(), component.GetProperty("rowVersion").GetInt64(), structure.GetProperty("id").GetGuid(), structure.GetProperty("rowVersion").GetInt64(),
            pushDevice.GetProperty("id").GetGuid(), pushDevice.GetProperty("rowVersion").GetInt64(), pullDevice.GetProperty("id").GetGuid(), mapRow.GetProperty("id").GetGuid(), mapRow.GetProperty("rowVersion").GetInt64(),
            removalMap, 1, unmapped, 1, mapNo,
            leaveType.GetProperty("id").GetGuid(), leaveType.GetProperty("rowVersion").GetInt64(), leaveEntry.GetProperty("id").GetGuid(),
            leaveDraft.GetProperty("id").GetGuid(), leaveDraft.GetProperty("rowVersion").GetInt64(), leaveApproved, yearEndRun, toLeaveType, mover,
            overtime, penalty, lockedPeriod, lockRun, adjustment, lockedEmployment, lockedStart, oneTime, payRun, runPeriod, freePeriod, payInput, waitingInput,
            category, claimCurrency, draftClaim.GetProperty("id").GetGuid(), draftClaim.GetProperty("rowVersion").GetInt64(), waitingId, waitingLine,
            loanType.GetProperty("id").GetGuid(), loanType.GetProperty("rowVersion").GetInt64(), loanPolicyId, loanDeduction, loanEmployment, loanApproved, loanActive,
            course, sessionId, session.GetProperty("rowVersion").GetInt64(), enrolmentId, learningRecord, plannedSession, heldSession, heldEnrolment,
            docs[0], docs[1], docs[2], docs[3], docs[4], docTypeCode, docType.GetProperty("rowVersion").GetInt64(),
            draftFormId, draftForm.GetProperty("rowVersion").GetInt64(), draftVersion.GetProperty("id").GetGuid(), draftVersionRow, activeFormId, activeForm.GetProperty("rowVersion").GetInt64(), activeVersionId,
            formResponse.GetProperty("id").GetGuid(), formResponse.GetProperty("rowVersion").GetInt64(),
            letters[0], letters[1], letters[2], letters[3], letters[4], letters[5], letterTypeCode, letterType.GetProperty("rowVersion").GetInt64(), letterEvent,
cycleId, cycle.GetProperty("rowVersion").GetInt64(), draftCycleId, draftCycle.GetProperty("rowVersion").GetInt64(), participant.GetProperty("id").GetGuid(), participant.GetProperty("rowVersion").GetInt64(),
            draftGoal.GetProperty("id").GetGuid(), draftGoal.GetProperty("rowVersion").GetInt64(), agreedGoal.GetProperty("id").GetGuid(), agreedGoal.GetProperty("rowVersion").GetInt64(), lateEmployment, perfEmployment, excludedParticipant, appraisalId,
ckTemplate.GetProperty("id").GetGuid(), ckTemplate.GetProperty("rowVersion").GetInt64(), ckRetire.GetProperty("id").GetGuid(), ckChecklist, ckCancel, ckClaim, ckDone, ckNa, ckWaive, ckEmployment,
            pubs[0], pubs[1], pubs[2], pubs[3], pubs[4], pubs[5],
            sepNew, sepRead, sepReverse, 1, sepExit, 1, sepProbation,
            svcHandle, svcCancel,
            cplObligation.GetProperty("id").GetGuid(), cplObligation.GetProperty("rowVersion").GetInt64(), cplRetire.GetProperty("id").GetGuid(), cplTasks[0].GetProperty("id").GetGuid(), cplTasks[0].GetProperty("rowVersion").GetInt64(), cplProof,
            cplTasks[1].GetProperty("id").GetGuid(), cplTasks[1].GetProperty("rowVersion").GetInt64(), cplTasks[2].GetProperty("id").GetGuid(), cplTasks[2].GetProperty("rowVersion").GetInt64(),
            cplTemplate.GetProperty("id").GetGuid(), cplTemplate.GetProperty("rowVersion").GetInt64(), cplTemplateRetire.GetProperty("id").GetGuid(),
            trainingRule.GetProperty("id").GetGuid(), trainingRule.GetProperty("rowVersion").GetInt64(), trainingPair[0], trainingPair[1], trainingRuleOff.GetProperty("id").GetGuid(),
            rvCycle, rvParticipant, rvRater, rvProposed, rvCancel, rvSignParticipant, rvSigned,
            compGrade,
            bondRead.GetProperty("id").GetGuid(), bondWaive.GetProperty("id").GetGuid(),
            ownAccount);
    }

    private static object ClaimLine(Material m) =>
        new { categoryId = m.Category, expenseDate = Iso(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2)), amount = 10m, currencyCode = m.ClaimCurrency, description = "Probe expense" };

    private static readonly string[] SelfOnly = ["self"];

    private static readonly object ReviewFormSchema = new
    {
        scales = new[] { new { code = "five", name = new { en = "Five" }, min = 1, max = 5 } },
        blocks = new object[] { new { id = "note", kind = "text", label = new { en = "Note" } }, new { id = "c1", kind = "competency", label = new { en = "Competency" }, scale = "five", weight = 1 } },
    };

    private static readonly object NobodyRule = new { conditions = new[] { new { attribute = "employee_type", @operator = "equals", values = new[] { "nobody_has_this_type" } } } };

    private static readonly string[] AllReviewTypes = ["self", "manager", "skip_level", "peer"];

    private static readonly object FormSchema = new { scales = Array.Empty<object>(), blocks = new object[] { new { id = "note", kind = "text", label = new { en = "Note" } } } };

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private async Task OkAsync(string host, string token, string path, object body, CancellationToken ct)
    {
        var reply = await SendAsync(host, token, HttpMethod.Post, path, Json(body), hints: false, ct);
        if (reply.Status != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"HR probe material {path}: {(int)reply.Status} {Short(reply.Body)}");
        }
    }

    private async Task<JsonElement> PostAsync(string host, string token, string path, object body, CancellationToken ct)
    {
        var reply = await SendAsync(host, token, HttpMethod.Post, path, Json(body), hints: false, ct);
        return reply.Status is HttpStatusCode.Created or HttpStatusCode.Accepted ? JsonDocument.Parse(reply.Body).RootElement.Clone()
            : throw new InvalidOperationException($"HR probe material {path}: {(int)reply.Status} {Short(reply.Body)}");
    }

    private async Task PutAsync(string host, string token, string path, object body, CancellationToken ct)
    {
        var reply = await SendAsync(host, token, HttpMethod.Put, path, Json(body), hints: false, ct);
        if (reply.Status != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"HR probe material {path}: {(int)reply.Status} {Short(reply.Body)}");
        }
    }

    /// <summary>
    /// The positive control of <c>GET /api/hrm/duplicates</c>: <paramref name="firstPage"/> is the endpoint's own answer to A; the case is
    /// looked for on it and then on the following pages (<c>next</c>). Every probe run adds an open case, so after 50 runs a case
    /// is no longer on the first page (the S1.23b review saw this fail locally).
    /// </summary>
    private async Task<bool> QueueListsAsync(string host, string token, string firstPage, Guid caseId, CancellationToken ct)
    {
        var first = JsonDocument.Parse(firstPage).RootElement.Clone();
        var cases = first.GetProperty("items").EnumerateArray().ToList();
        if (first.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String)
        {
            cases.AddRange(await OpenCasesAsync(host, token, next.GetGuid(), ct));
        }

        return cases.Exists(c => c.GetProperty("id").GetGuid() == caseId);
    }

    /// <summary>Every open duplicate case of the customer from <paramref name="after"/> on, following <c>next</c> page by page.</summary>
    private async Task<List<JsonElement>> OpenCasesAsync(string host, string token, Guid? after, CancellationToken ct)
    {
        var cases = new List<JsonElement>();
        while (true)
        {
            var page = await GetAsync(host, token, "/api/hrm/duplicates?limit=200" + (after is { } a ? "&after=" + a : string.Empty), ct);
            cases.AddRange(page.GetProperty("items").EnumerateArray());
            if (!page.TryGetProperty("next", out var next) || next.ValueKind != JsonValueKind.String)
            {
                return cases;
            }

            after = next.GetGuid();
        }
    }

    private async Task<JsonElement> GetAsync(string host, string token, string path, CancellationToken ct)
    {
        var reply = await SendAsync(host, token, HttpMethod.Get, path, null, hints: false, ct);
        return reply.Status == HttpStatusCode.OK ? JsonDocument.Parse(reply.Body).RootElement.Clone()
            : throw new InvalidOperationException($"HR probe material {path}: {(int)reply.Status} {Short(reply.Body)}");
    }

    private async Task<Reply> SendAsync(string host, string? token, HttpMethod method, string pathAndQuery, string? body, bool hints, CancellationToken ct, string? actsElsewhere = null)
    {
        using var client = TenancyFixture.Client(app, host, token);
        if (actsElsewhere is not null)
        {
            client.DefaultRequestHeaders.Add(Infrastructure.ActsElsewhere.Header, actsElsewhere);
        }

        var separator = pathAndQuery.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        var target = hints ? pathAndQuery + separator + "tenant=" + fx.CodeA + "&tenantCode=" + fx.CodeA : pathAndQuery;
        using var request = new HttpRequestMessage(method, target);
        if (body is not null && method == HttpMethod.Post && pathAndQuery == "/api/hrm/policy-publications")
        {
            // S1.24c: a draft is made with its PDF, so the probe sends the form the screen sends.
            var write = JsonDocument.Parse(body).RootElement;
            var form = new MultipartFormDataContent
            {
                { new StringContent(write.GetProperty("companyId").GetString()!), "companyId" },
                { new StringContent(write.GetProperty("policyCode").GetString()!), "policyCode" },
                { new StringContent(write.GetProperty("title").GetProperty("en").GetString()!), "titleEn" },
            };
            var pdf = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF\n"));
            pdf.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(pdf, "file", "probe.pdf");
            request.Content = form;
        }
        else if (body is not null && method == HttpMethod.Post && pathAndQuery == "/api/hrm/card-statements/read-file")
        {
            // S1.75d: the statement file as the screen sends it, with the columns chosen.
            var csv = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonDocument.Parse(body).RootElement.GetProperty("csv").GetString()!));
            csv.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            request.Content = new MultipartFormDataContent
            {
                { csv, "file", "probe.csv" }, { new StringContent("Date"), "dateColumn" }, { new StringContent("Amount"), "amountColumn" }, { new StringContent("yyyy-MM-dd"), "dateFormat" },
            };
        }
        else if (body is not null && method == HttpMethod.Post && pathAndQuery.StartsWith("/api/hrm/parallel-", StringComparison.Ordinal) && (pathAndQuery.EndsWith("/import", StringComparison.Ordinal) || pathAndQuery.Contains("/import?", StringComparison.Ordinal)))
        {
            // S1.62a: the legacy file or the mapping file is sent as the screen sends it (a form with the file, the column mapping and "preview").
            var write = JsonDocument.Parse(body).RootElement;
            var form = new MultipartFormDataContent { { new StringContent("true"), "preview" } };
            if (write.TryGetProperty("companyId", out var company))
            {
                form.Add(new StringContent(company.GetString()!), "companyId");
            }

            if (write.TryGetProperty("mapping", out var mapping))
            {
                form.Add(new StringContent(mapping.GetRawText()), "mapping");
            }

            var csv = new ByteArrayContent(Encoding.UTF8.GetBytes(write.GetProperty("csv").GetString()!));
            csv.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
            form.Add(csv, "file", "probe.csv");
            request.Content = form;
        }
        else if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }

        if (body is not null && pathAndQuery.Contains("/attendance/devices/", StringComparison.Ordinal) && pathAndQuery.Contains("/push", StringComparison.Ordinal)
            && pushSecrets.TryGetValue(Guid.Parse(pathAndQuery.Split('/')[5]), out var secret))
        {
            request.Headers.Add("X-Erp-Signature", Erp.Hrm.Application.Attendance.DeviceRules.SignatureHeader(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), body));
        }

        if (pathAndQuery is "/api/hrm/attendance/mobile-punches" or Trails + "/points")
        {
            request.Headers.Add("Idempotency-Key", "probe-" + Guid.NewGuid().ToString("N")); // a mobile command (S1.64b, S1.81b): each call is a new action
        }

        if (hints)
        {
            request.Headers.Add("X-Tenant", fx.CodeA);
            request.Headers.Add("X-Tenant-Code", fx.CodeA);
            request.Headers.Add("X-Forwarded-Host", fx.HostA);
            request.Headers.Add("Forwarded", "host=" + fx.HostA);
        }

        using var response = await client.SendAsync(request, ct);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>A valid template body (S1.25a): one item the employee does, due on the joining date. A code makes a new template; a row version changes the existing one.</summary>
    private static object CkTemplateBody(Material m, string? code, long? rowVersion) => new
    {
        companyId = m.Org.Company, code, kind = "onboarding", name = new { en = "Probe checklist" }, appliesRule = new { conditions = Array.Empty<object>() }, rowVersion,
        items = new[] { new { title = new { en = "Sign the joining form" }, ownerKind = "employee", dueOffsetDays = 0, isClearance = false } },
    };

    /// <summary>A valid obligation body (S1.46a): monthly, due on the 15th of the next month, one reminder lead; a code makes a new one, a row version changes the existing one.</summary>
    private static object CplObligationBody(Material m, string? code, long? rowVersion) => CplObligationBody(m.Org.Company, code, rowVersion);

    private static object CplObligationBody(Guid company, string? code, long? rowVersion) => new
    {
        companyId = company, code, name = new { en = "Probe obligation" }, authority = "Probe authority", recurrence = new { frequency = "monthly", anchorMonth = 1, dueMonthsAfter = 1, dueDay = 15 },
        leadDays = new[] { 7 }, rowVersion,
    };

    /// <summary>A valid register template body (S1.46a): the muster roll with two columns.</summary>
    private static object CplTemplateBody(Material m, string? code, long? rowVersion) => CplTemplateBody(m.Org.Company, code, rowVersion);

    private static object CplTemplateBody(Guid company, string? code, long? rowVersion) => new
    {
        companyId = company, code, name = new { en = "Probe register" }, registerKind = "muster_roll", fileType = "csv", rowVersion,
        layout = new { columns = new[] { new { field = "employeeNo", label = new { en = "Employee no" } }, new { field = "presentDays", label = new { en = "Present" } } } },
    };

    private static string Json(object value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

    private static string Short(string body) => body.Length <= 300 ? body : body[..300] + "…";

    private sealed record Reply(HttpStatusCode Status, string Body);
}
