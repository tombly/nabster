# Daily Report

A short summary of the current month's spending for a selected set of budget
categories, rendered as plain text and HTML. It is emailed on a schedule via
the function app and can also be generated locally from the CLI. This document
is the behavioral contract for the report — if the report looks wrong, check
the behavior here before changing the code.

## Delivery pipeline

1. A logic app (`Deployments/infra.bicep`) fires daily at **9:00 AM Pacific**.
2. It POSTs to the function app's `IncomingMessage` endpoint with:
   `{ isDemo: false, emailAddresses: [...], categoryNames: ["Discretionary", "Groceries", "Unplanned"] }`.
   The category list and recipients are configured in the bicep template.
3. The function app builds the report and, when `emailAddresses` is present,
   sends it via SMTP2GO (subject "Nabster Notification") with the plain-text
   body and HTML alternative. The plain text is also returned as the HTTP
   response body.
4. The CLI can build the same report directly (`report daily`) or through the
   function app (`report daily --url ...`). Only the CLI's direct path prints
   the text; no email is sent unless `--email-addresses` is passed to the
   server path.

## Data source

- The report fetches the **full budget export** (`GET /budgets/{id}`) via
  `GetBudgetDetailAsync`. The budget is looked up by name, or the first budget
  in the account is used when no name is given.
- Category amounts (`budgeted`, `activity`, `balance`) in that response are
  for the **current month in UTC**.
- Deleted and hidden categories are excluded. If `categoryNames` is provided,
  categories are filtered by name (case-insensitive). Categories are sorted by
  name.

## The budgeting workflow this report assumes

The budget is run "assign to cover": money is **not** assigned to categories
up front. Spending happens first, and the assigned amount is bumped up later
to cover it. Consequences for the YNAB data mid-month:

- `budgeted` is $0 for most categories most of the month.
- `balance` (Available) for a spending category is therefore **zero or
  negative** during the month — it equals whatever has been spent but not yet
  covered. It says nothing about how much of the month's budget remains.
- The only stable notion of "this month's budget" is the category's **goal
  target** (`goal_target`).

This is the assumption that has repeatedly caused bugs: any logic that colors
or measures spending categories by `balance` (Available) will show everything
as overspent/red mid-month. **Always measure spending categories against the
goal target.**

## Per-category calculation

| Value | Rule |
|---|---|
| `target` | `goal_target` when > 0; otherwise the assigned amount (`budgeted`). |
| `amount` (headline) | With a target: `target + activity` — the amount left to spend this month, independent of how much has been assigned so far. Goes negative by exactly the overspend. Without a target: `balance`. |
| `percent` | `abs(activity) / target`, only when `target > 0` and `activity ≠ 0`; otherwise omitted (no bar line). |

Display rules (both text and HTML):

- With a percent line, the headline shows just the amount (e.g. `$1,599`) and
  the bar line shows `6% of $1,700 spent`.
- Without a percent line and with a target, the headline shows
  `amount/target` (e.g. `$500/$500`). With no target it shows just the amount.
- `$0` is shown unsigned; negative amounts show a leading minus.

HTML colors:

- Amount: green when positive, red when negative, gray when zero.
- Bar: red when the amount is negative (over target); otherwise green below
  75%, amber from 75–100%, red above 100%. Bar width is capped at 100%.

Examples (from real data):

| State | Rendering |
|---|---|
| Spent $101 of $1,700 target | `$1,599` green, 6% green bar |
| Spent $112 of $120 target | `$8` green, 94% amber bar |
| Spent $400 of $400 target | `$0` gray, 100% amber bar |
| Spent $53 of $42 target | `-$11` red, 126% red bar (capped width) |
| No goal, no activity (Unplanned) | `$0` gray, no bar |
| No goal, positive balance (LOC) | balance in green, no bar |

## Footer

The footer shows the date and percent of the month elapsed with a progress
bar. The date and day-of-month are computed in **America/Los_Angeles** time.

## Known caveats

- **UTC month boundary**: YNAB serves current-month amounts based on UTC. A
  report built between 4–5 PM Pacific and midnight Pacific on the last day of
  the month reports the *next* (empty) month. The 9 AM Pacific schedule stays
  clear of this window.
- **Goal cadence**: `goal_target` is the amount per cadence period. For
  non-monthly goals (weekly, yearly, every-N-months, by-date) the report still
  treats it as a monthly amount, so `percent` and the remaining amount are
  approximations. The emailed categories all have monthly NEED goals, so this
  only affects the all-categories CLI view.
- **Refunds**: positive activity increases the remaining amount, but the
  percent uses `abs(activity)`, so a net-refund month shows a nonzero percent
  "spent".
