# A PIN at the shared check-in screen (G21)

For the customer's administrator and HR. Without the PIN everything stays as it is.

## Before switching on
1. Everybody who uses the screen needs a number: *Attendance devices*, tab *Device users*, "all devices".
2. Each screen signs in with a user of its own that holds only the right to use the kiosk (limits count per screen).
3. On the screen's browser switch off saving and suggesting passwords, and show the page alone (kiosk mode). The page asks the browser not to keep the PIN; the setting makes sure.
4. Tell people. They choose their PIN on *My attendance*, card "PIN for the shared check-in screen", as soon as it is switched on.

## Switching on
*Settings*, area attendance, "Shared check-in screen: ask for a PIN", for the company. This starts the changeover (14 days unless you set another number first):
- whoever has a PIN is asked for it from the first moment;
- whoever never had one goes on with the number alone, and the screen tells them after each check-in from which day they need one.

*Attendance devices*, tab *Kiosk PINs*, shows who has none yet. Too many missing near the end: raise "days of changeover".

## People who cannot sign in, or forgot their PIN
Tab *Kiosk PINs*: choose the people (up to 50 on a page), "Give start codes". Each code is shown once; "Print" puts all of them on paper. Hand each person only their own, in person: somebody without a sign-in hears nothing from the program when a code is given or used. At the screen they press "I have a start code from HR", type number and code, and choose their PIN. A code is good for seven days and works once, only at a screen with a sign-in of its own: a screen signed in as whoever gave the code refuses it. The PIN
the person had ends the moment the code is made, and the number alone is not enough again. HR cannot see or choose anybody's PIN; for your own, use your own page.

## "This number and PIN do not fit together"
The screen says the same whatever is wrong, on purpose. Look in the tab: "None yet" or "Start code until" explains most cases. After 5 wrong PINs in 15 minutes the number pauses at that screen. The person can wait, use another screen, or choose a new PIN on *My attendance*. They are told about it;
if it was not them, somebody tried their number: the security log (*Security*, event `hrm.kiosk_pin.paused`) names the screen and the time.
"Too many wrong numbers were typed here" is the limit of the whole screen. Slips that end with the right PIN do not count. If a gate still stops in the first days, because many people give up after a wrong PIN, raise "Shared check-in screen: wrong numbers before it stops" for that time.

## Switching off
The same setting. It works at once, everybody's number alone is enough again. PINs are kept; switching on again starts a new changeover.

## Rights
`hrm.kiosk_pins.manage` (HR administrator): the list and the codes. The tab stands on *Attendance devices*, so the person also needs `hrm.attendance_devices.read`. A role of your own gets both by hand.
