# Scheduled report delivery (FR-ADM-OPS-10, S1.74b2)

An administrator with `itg.report_schedules.manage` schedules an export (any list the export centre can export) to be made daily, weekly or monthly for named users.

## How it works
- `POST /api/itg/scheduled-reports` saves the definition: source list, filters, columns, format (csv or xlsx), recipients (1 to 50 active users), frequency, time of day and time zone. The definition is checked as the person saving it: a list they cannot export, a sensitive field, a reason requirement or an approval requirement refuses the save.
- At each due time the job `kernel.report_delivery` (every 5 minutes, worker host) makes one run per recipient. The run asks the export centre for a file **as that recipient**, so permission, data scope and field security are the recipient's own. The recipient gets the notice "report ready" with a link to the export centre; the file is downloaded there (only its maker can download it) and expires by the export centre's rule.
- A definition that has become sensitive, needs a reason or needs approval fails its runs with the error key.
- Three failed runs in a row pause the schedule (`pausedReason`). `POST .../{id}/resume` starts it again.

## Endpoints
`GET /api/itg/scheduled-reports[?status=]`, `GET .../failures`, `POST`, `GET|PUT|DELETE .../{id}`, `POST .../{id}/pause|resume`, `GET .../{id}/runs`. Every change is in the change log.

## Operations
Nothing is sent outside the system. Test and sandbox copies run the same jobs but the notice goes only to their own users. A schedule is deleted with its run history.
