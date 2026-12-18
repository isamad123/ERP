# ID cards and the public check (S1.73a, FR-HRM-EMP-14)

What an operator or a customer administrator sets before the first ID card, and what the public check answers. Rulings R-957, R-1152, R-1352, R-1356 and R-1359
(`docs/registers/risks-and-changes.md`).

## Before the first card
1. **Public address** `hrm.idcard.verify_base_url` (tenant setting, no default): the customer's own public https address, for example `https://hr.example.com`. The QR code of
   every card opens `<address>/api/public/id-cards/<reference>`. Plain http, another scheme, a query or an empty value is refused: no card is issued
   (`errors.hrm.id_card.no_verify_address`) until it is set (review S1.73 L10). Give this customer's own host name, never another organisation's site: the product cannot check
   the host name against the customer's registered host names.
2. **Call limits** `hrm.idcard.verify_rate_per_minute` (per caller address) and `hrm.idcard.verify_customer_rate_per_minute` (whole customer). Both have no default; the check
   answers "not found" to everyone until both are set.
3. **Template** `id_card` (English and Urdu are seeded); a customer may change its wording in the template screens.

## Choosing the whole-customer limit (review S1.73 L5)
The whole-customer limit is shared by every caller. A flood of calls from many addresses uses it up, and then every genuine check (a guard at the gate, a bank) answers 429
for the rest of that minute. That is the price of the limit. Set it well above the expected guard traffic, for example ten times the busiest minute you expect, and keep the
per-address limit low (a guard checks a handful of cards a minute).

## What the check answers
One word, never a name, number, photograph, company or date: `valid`, `expired` (past the card's own end date), `revoked` (replaced, lost, revoked, or its employment is no
longer current: separated, cancelled or past its separation date) or `not_found` (unknown, malformed, closed check). A card ends by itself when its employment's separation
takes effect, when a waiting linked hire is cancelled and when the person's identity is erased (R-1352, R-1353); HR does not need to revoke it by hand.

## Rate windows
Calls are counted in `hrm.public_rate_windows` (keyed hashes, never an address). Rows older than an hour are removed by the check itself and by the careers page, one call in
fifty (review S1.73 L4).
