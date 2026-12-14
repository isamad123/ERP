# Clickable prototype test of the app (FR-HRM-MUX-13; slice S1.65 finding 10)

**Status: open until the product owner runs it with real users.** A coding session cannot produce clickable prototypes or test them with people. This page lists what to prototype and how to run the test; the result is recorded on register line R-921.

## Screens to prototype (in this order)
1. Company setup: type a code, scan a QR, managed phone.
2. Sign-in, second code, "this phone needs approval", lock screen and fingerprint prompt.
3. Home with its cards, in English and in Urdu (right-to-left).
4. "Not available" for a part the company does not use, and for a part not ready yet.
5. Sync status: a waiting item, an accepted item, a refused item, a conflict with "keep the company's version" and "send mine again".
6. Settings: language, notifications, security, my phones, sign out with items not yet sent.
7. Later slices add: punch, leave request, payslip notice, task approval (S1.68 to S1.71).

## Who
Five to eight people from one customer: two employees on low-end phones, one line manager, one HR user, at least two who read Urdu first. Do not coach them.

## Script (about 25 minutes each)
For each task say only the goal, and note: did they finish, how long, where they hesitated, what they said.
- "You got a new phone. Set it up for your company." (code or QR)
- "Sign in and find out if anything is waiting for you."
- "Your phone has no signal. Make a change and tell me whether the company has it yet." (they must be able to say *not yet, it is saved on the phone*)
- "The signal is back. Tell me what happened to your change." (accepted, refused, waiting for review)
- "Switch the app to Urdu, then back."
- "Find where you would turn off alerts."
- "You are selling this phone. Sign out." (they must notice the warning about unsent items)

## Pass rule (proposed; recommendation stands unless the owner objects)
At least 80 percent finish each task unaided, nobody mistakes "saved on the phone" for "accepted", and every Urdu reader finds the screens natural to read. Findings go to the owner's list; a severity-1 or severity-2 finding is a release gate (ROA-04).
