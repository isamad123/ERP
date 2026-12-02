# Urdu glossary (FR-UX-CNT-06, FR-UX-I18-14; slice S1.19a, Q8)

One agreed Urdu word for each HR, payroll and administration term, so the product reads as one voice.

**How this file works**
- It is a repository file. Changing a term needs the native reviewer's agreement (Q8); later slices may add terms marked `to review`.
- The first draft below was made on 2026-12-02 from what the catalogues already use most often (the count is in Notes), so the
  starting point is the product's own habit, not a new vocabulary. **Every row is `to review` until the native reviewer agrees; the rows marked `agreed` were ruled or confirmed by the reviewer Ibrahim Samad on 2026-12-02 (leave, holiday, pay group, balance, export).**
- `python3 build/i18n-gate.py` reads the table. For each English term it looks at the English texts that contain the term and
  warns (it does not fail the build) when the Urdu text uses a word from the **Avoid** column. Several words in Avoid are
  separated by commas. Rows with nothing to avoid are written `-`.
- Columns: English term | Urdu term | Avoid | Notes | Where used | Status.

| English term | Urdu term | Avoid | Notes | Where used | Status |
|---|---|---|---|---|---|
| leave | چھٹی | رخصت | Agreed by the reviewer Ibrahim Samad, 2026-12-02. رخصت stays only where it means leaving the company (leavers and exits: رخصت ہونے والے, رخصتی کی تاریخ). | leave, attendance, team, workspace | agreed |
| holiday | تعطیلات | - | Agreed by the reviewer Ibrahim Samad, 2026-12-02: تعطیلات means public holidays (singular تعطیل). Not چھٹی, which is leave. Optional holidays: اختیاری تعطیلات. | calendars, rosters | agreed |
| weekly off | ہفتہ وار تعطیل | ہفتہ وار چھٹی | Ruled by Ibrahim Samad, 2026-12-02: ہفتہ وار تعطیل everywhere (plural ہفتہ وار تعطیلات), because چھٹی means leave. 34 texts changed. | rosters, attendance | agreed |
| employee | ملازم | ورکر | Plural ملازمین. | everywhere | to review |
| attendance | حاضری | اٹینڈنس | Present and absent days. | attendance | to review |
| payroll | پے رول | - | A transliteration, as on the menu. | payroll | to review |
| pay run | پے رن | تنخواہ رن | One calculation of pay for a period. | payroll | to review |
| pay group | پے گروپ | تنخواہ گروپ | Ruled by Ibrahim Samad, 2026-12-02. | payroll set-up | agreed |
| payslip | پے سلپ | - | Ruled by Ibrahim Samad, 2026-12-02: پے سلپ stays as it is. One text (`tpl.kind.payslip`) says تنخواہ کی پرچی and was left unchanged. | payslips | agreed |
| salary | تنخواہ | - | The adjective is تنخواہی (pay period: تنخواہی مدت). | payroll | to review |
| allowance | الاؤنس | - | Plural الاؤنسز. | compensation | to review |
| benefit | مراعات | - | Also used for perquisites; the reviewer may want a separate word for each. | compensation, benefits | to review |
| deduction | کٹوتی | ڈیڈکشن | Plural کٹوتیاں. | payroll | to review |
| overtime | اوور ٹائم | اضافی وقت | | attendance, payroll | to review |
| bonus | بونس | - | | payroll | to review |
| arrears | بقایاجات | - | Pay owed for earlier periods (retroactive differences). | payroll | to review |
| gratuity | گریجویٹی | - | | payroll, separations | to review |
| provident fund | پراویڈنٹ فنڈ | - | | payroll | to review |
| loan | قرض | - | | loans | to review |
| advance | پیشگی | - | Salary advance. | loans, payroll | to review |
| installment | قسط | - | Plural اقساط. | loans | to review |
| payment | ادائیگی | - | Plural ادائیگیاں. | payments | to review |
| bank account | بینک اکاؤنٹ | بینک کھاتہ | | payments, employee records | to review |
| balance | بیلنس | بقایا | Ruled by Ibrahim Samad, 2026-12-02. بقایاجات stays for arrears (pay owed for earlier periods). | leave, loans | agreed |
| approval | منظوری | اپروول | Plural منظوریاں. | approvals | to review |
| approver | منظور کنندہ | - | Plural منظور کنندگان. | approvals | to review |
| request | درخواست | ریکویسٹ | Plural درخواستیں. | everywhere | to review |
| approve | منظور کریں | - | The button. | approvals | to review |
| reject | مسترد کریں | - | The button. | approvals | to review |
| draft | مسودہ | - | | everywhere | to review |
| submit | جمع کرائیں | - | The button. | requests | to review |
| claim | دعویٰ | - | Expense and benefit claims. Plural دعوے. | expenses, benefits | to review |
| expense | اخراجات | - | | expenses | to review |
| company | کمپنی | - | A legal entity. | everywhere | to review |
| branch | برانچ | شاخ | | organization | to review |
| department | شعبہ | ڈیپارٹمنٹ, محکمہ | Plural شعبے. | organization | to review |
| unit | یونٹ | - | An organization unit. | organization | to review |
| position | عہدہ | - | A budgeted post. Plural عہدے. | positions | to review |
| grade | گریڈ | - | | positions, compensation | to review |
| cost centre | لاگتی مرکز | - | | organization | to review |
| shift | شفٹ | - | Plural شفٹیں. | attendance | to review |
| roster | روسٹر | - | | attendance | to review |
| probation | آزمائشی مدت | - | | people | to review |
| resignation | استعفیٰ | - | | separations | to review |
| separation | علیحدگی | - | Leaving the company, for any reason. | separations | to review |
| clearance | کلیئرنس | - | | separations | to review |
| goal | ہدف | - | Plural اہداف. | performance | to review |
| training | تربیت | - | | learning | to review |
| course | کورس | - | | learning | to review |
| certificate | سرٹیفکیٹ | - | | learning, documents | to review |
| document | دستاویز | - | Plural دستاویزات. | documents | to review |
| letter | خط | - | An HR letter. Plural خطوط. | letters | to review |
| policy | پالیسی | - | | policies, set-up | to review |
| report | رپورٹ | - | Plural رپورٹیں. | reports | to review |
| dashboard | ڈیش بورڈ | - | | reports | to review |
| notification | اطلاع | - | Plural اطلاعات. | notifications | to review |
| role | کردار | - | An access role. | access | to review |
| permission | اجازت | - | Plural اجازتیں. | access | to review |
| user | صارف | - | Plural صارفین. | access | to review |
| setting | ترتیب | - | Plural ترتیبات. | settings | to review |
| audit | آڈٹ | - | | audit | to review |
| tax | ٹیکس | - | | payroll | to review |
| password | پاس ورڈ | پاسورڈ | | sign-in | to review |
| e-mail | ای میل | ایمیل | | everywhere | to review |
| export | برآمد | - | Ruled by Ibrahim Samad, 2026-12-02: ایکسپورٹ stays where it is (7 texts) next to برآمد (the rest); both are accepted. | exports | agreed |
| import | درآمد | امپورٹ | | imports | to review |
| delete | حذف | ڈیلیٹ | | everywhere | to review |
| cancel | منسوخ | کینسل | | everywhere | to review |
| search | تلاش | سرچ | | everywhere | to review |
