# Design brief: new look for the HRMIS (CR-195)
Status: design agreed by the product owner on 2026-12-24; **nothing built; the build waits for the product owner's explicit go-ahead.**
Canvas (private to the product owner's account): https://claude.ai/artifact/UCrmJwj3L5Z37YmBycgzYg (version 1798096012-8b33).

## Decisions
- Direction A "Boardroom"; B and C not taken forward.
- Menu: full side menu with names, a "My space" group and "Approvals" with a count.
- Font: Inter for English and numbers. Urdu: Naskh on working pages; Nastaliq only for the large sign-in heading.
- Corners: 6 px buttons and fields, 8 px cards, 10 px dialogs and phone cards. Row spacing as drawn, keeping today's three densities.
- Themes: light, dark, high contrast. Phone app included, same colours.

## Colours (light | dark)
- Header #0B1F3A | #060F1D; side menu #0F2747 | #0D1B30; page #F3F5F9 | #0A1526; card #FFFFFF | #13233C
- Text #0F1B2D | #E9EFF8; quieter text #4A5A74 | #AAB9CF
- Main button #1F4E9C on #FFFFFF | #8DB4F5 on #0A1A33; field and button outline #7C8AA0 | #7187A8
- Gold accent #C9A24B | #D9B65F; focus ring #2B6CC9 (on navy #8DB4F5) | #6FA3EE
- Success #14633A on #DDF2E6 | #8ADBA9 on #143524; warning #7A4B00 on #FFF1CF | #F5C87A on #3C2D10; problem #9B1C1C on #FDE3E3 | #FFB0A8 on #431C1C
- Final reject or delete button #B3261E on white | dark value set in the build

## Rules for the look
Blue is for actions; solid red only for the final step of a reject or delete. Gold is a small accent, never text or an icon on white (2.4 to 1). "Approve" stays well away from "Reject". Forms list all mistakes at the top and repeat each under its field. The phone home screen shows no salary figure.

## For the build
- Change the design tokens (`web/packages/ui/tokens/tokens.json`) and the shared components, not each screen.
- Run the full contrast check on all three themes. Bundle Inter and Nastaliq with the product and record their licences in `docs/registers/dependencies.md`; load Nastaliq only on the Urdu sign-in page.
- Stay within 285 KB for the web shell and 3.3 MB for the phone app; if Inter does not fit in the app, go back to the product owner.
- Names, amounts, menu entries and wording in the pictures are examples. "Hide amounts", "Ask about this payslip" and the form's list of parts may not exist today: check each before building it.

## Still open
High-contrast theme not drawn; the Urdu wording needs the Urdu reviewer; customers' own brand colours must still work.
