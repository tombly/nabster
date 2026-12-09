using Ynab.Api.Client.Enums;
using Ynab.Api.Client.Extensions;
using Ynab.Api.Client.Models;

namespace Nabster.Reporting.Services;

/// <summary>
/// What happens to a month's assigned amount in a <see cref="RetargetPlan"/>.
/// </summary>
public enum RetargetMonthKind
{
    /// <summary>Up to and including the payment month: assigned covers the month's activity exactly.</summary>
    Cleanup,

    /// <summary>The month after the payment through the current month: assigned is what the new target needs.</summary>
    CatchUp
}

/// <summary>
/// What happens to the category's target in a <see cref="RetargetPlan"/>.
/// </summary>
public enum RetargetTargetAction
{
    /// <summary>The target already starts in the restart month with the new amount.</summary>
    None,

    /// <summary>The target already starts in the restart month, so only its amount changes.</summary>
    UpdateAmount,

    /// <summary>The target starts in another month, so it's deleted and has to be recreated in YNAB.</summary>
    Delete
}

/// <summary>
/// One month of a category's history and the assigned amount it gets. Amounts
/// are in milliunits.
/// </summary>
/// <param name="Month">The first day of the month</param>
/// <param name="Kind">Whether the month is cleaned up or caught up</param>
/// <param name="Activity">The month's activity</param>
/// <param name="Assigned">The month's assigned amount now</param>
/// <param name="NewAssigned">The month's assigned amount after the change</param>
/// <param name="DueMonth">For catch-up months, the month the new target is next due</param>
/// <param name="UnderFunded">What YNAB currently reports as underfunded for the month</param>
public record RetargetMonth(
    DateOnly Month,
    RetargetMonthKind Kind,
    long Activity,
    long Assigned,
    long NewAssigned,
    DateOnly? DueMonth,
    long? UnderFunded)
{
    public bool IsChanged => Assigned != NewAssigned;
}

/// <summary>
/// The changes that restart a category's target at a new amount. Amounts are in
/// milliunits.
/// </summary>
/// <param name="PlanId">The YNAB plan (budget) id</param>
/// <param name="Category">The category as it is now</param>
/// <param name="CurrentMonth">The first day of the current month</param>
/// <param name="PaidMonth">The month the bill was last paid</param>
/// <param name="IsPaidMonthDetected">True if the paid month was found from the activity rather than given</param>
/// <param name="RestartMonth">The month after the payment, where the new target starts</param>
/// <param name="NewTarget">The new target amount</param>
/// <param name="TargetSettings">A description of the target as it is now</param>
/// <param name="NewTargetSettings">A description of the new target, as entered in YNAB</param>
/// <param name="TargetAction">What happens to the target</param>
/// <param name="Months">Every month of the category's history up to the current month</param>
/// <param name="NewAvailable">The category's available balance after the change</param>
/// <param name="ReadyToAssign">Ready to Assign now</param>
/// <param name="Warnings">Things to check before applying the plan</param>
public record RetargetPlan(
    Guid PlanId,
    Category Category,
    DateOnly CurrentMonth,
    DateOnly PaidMonth,
    bool IsPaidMonthDetected,
    DateOnly RestartMonth,
    long NewTarget,
    string TargetSettings,
    string NewTargetSettings,
    RetargetTargetAction TargetAction,
    IReadOnlyList<RetargetMonth> Months,
    long NewAvailable,
    long ReadyToAssign,
    IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<RetargetMonth> Changes => [.. Months.Where(m => m.IsChanged)];

    public long Available => Category.Balance;

    /// <summary>
    /// Assigning more to the category takes it out of Ready to Assign, and
    /// assigning less puts it back.
    /// </summary>
    public long NewReadyToAssign => ReadyToAssign - (NewAvailable - Available);

    public int ApiCallCount => Changes.Count + (TargetAction == RetargetTargetAction.None ? 0 : 1);
}

/// <summary>
/// Restarts a repeating target at a new amount without leaving noise in the
/// category's history. Every month up to and including the last payment is
/// rewritten so assigned covers that month's activity exactly, keeping the
/// balance at zero. Every month from the one after the payment through the
/// current month is assigned what the new target needs, as if the new target
/// had been in place since the payment.
/// </summary>
/// <remarks>
/// YNAB doesn't keep a per-month copy of a target. It recalculates every month
/// from the target's creation month onward using the current amount, which is
/// why editing an amount leaves past months underfunded or overfunded. Months
/// before the creation month show no target at all, so the target has to start
/// in the month after the payment. The API can change an existing target's
/// amount but can't create a repeating target with a due date, so when the
/// target starts in another month it's deleted and has to be recreated in YNAB.
/// </remarks>
/// <param name="_ynabService">The YNAB service to read and update the budget with</param>
public class RetargetService(IYnabService _ynabService)
{
    /// <summary>
    /// YNAB rounds each month's needed amount up to the cent.
    /// </summary>
    private const long CentInMilliunits = 10;

    /// <summary>
    /// Works out the changes without making them.
    /// </summary>
    /// <param name="budgetName">Optional budget name; defaults to the last-used budget</param>
    /// <param name="categoryName">The category whose target changes</param>
    /// <param name="target">The new target amount</param>
    /// <param name="paidMonth">The month the bill was last paid; defaults to the latest month with spending</param>
    /// <param name="today">Today's date, which sets the current month</param>
    /// <returns>The plan to review and apply</returns>
    /// <exception cref="InvalidOperationException">The category or its target isn't supported</exception>
    public async Task<RetargetPlan> BuildPlanAsync(string? budgetName, string categoryName, decimal target, DateOnly? paidMonth, DateOnly today)
    {
        if (target <= 0)
            throw new InvalidOperationException("The target amount must be greater than zero.");

        var planDetail = await _ynabService.Client.GetPlanDetailAsync(budgetName).ConfigureAwait(false);
        var currentMonth = FirstOfMonth(today);

        var matches = planDetail.Categories!
            .Where(c => !c.Deleted)
            .Where(c => c.Name.Equals(categoryName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 0)
            throw new InvalidOperationException($"No category is named '{categoryName}'.");
        if (matches.Length > 1)
            throw new InvalidOperationException($"More than one category is named '{categoryName}'.");
        var category = matches[0];

        if (category.GoalType != CategoryGoalType.NEED || category.GoalTarget is not > 0)
            throw new InvalidOperationException($"'{category.Name}' doesn't have a 'Needed for spending' target. If retarget just deleted it, recreate it in YNAB first.");

        var period = PeriodInMonths(category.GoalCadence, category.GoalCadenceFrequency)
            ?? throw new InvalidOperationException($"'{category.Name}' has a weekly or one-time target. Only targets that repeat monthly or less often are supported.");
        if (period > 1 && category.GoalTargetMonth is null)
            throw new InvalidOperationException($"'{category.Name}' has a repeating target with no due date.");

        // The category as it was in each month up to the current one.
        var history = planDetail.Months!
            .Where(m => !m.Deleted && m.Month <= currentMonth)
            .OrderBy(m => m.Month)
            .Select(m => (m.Month, Category: m.Categories?.FirstOrDefault(c => c.Id == category.Id)))
            .Where(m => m.Category != null)
            .Select(m => (m.Month, Category: m.Category!))
            .ToArray();

        var paid = paidMonth is { } given
            ? FirstOfMonth(given)
            : history.LastOrDefault(m => m.Category.Activity < 0).Month;
        if (paid == default)
            throw new InvalidOperationException($"'{category.Name}' has no spending to restart the target from. Use --paid-month to choose the month.");
        if (paid > currentMonth || !history.Any(m => m.Month == paid))
            throw new InvalidOperationException($"The paid month can't be after the current month or before '{category.Name}' existed.");

        var restart = paid.AddMonths(1);
        var newTarget = (long)Math.Round(target * 1000m);

        // The payment was for the due date nearest the payment month, which
        // allows for bills paid a little early or late. The new target is first
        // due one period after that.
        DateOnly? nextDueDate = null;
        DateOnly? newDueDate = null;
        if (period > 1)
        {
            var anchor = category.GoalTargetMonth!.Value;
            var offset = MonthsBetween(FirstOfMonth(anchor), paid);
            var paidOccurrence = (int)Math.Floor((double)offset / period);
            if ((offset - paidOccurrence * period) * 2 > period)
                paidOccurrence++;
            newDueDate = anchor.AddMonths((paidOccurrence + 1) * period);

            // The anchor is the target's first due date, so it's never due before that.
            var currentOccurrence = (int)Math.Ceiling((double)MonthsBetween(FirstOfMonth(anchor), currentMonth) / period);
            nextDueDate = anchor.AddMonths(Math.Max(0, currentOccurrence) * period);
        }

        DateOnly DueMonth(DateOnly month)
        {
            if (period == 1)
                return month;

            var firstDueMonth = FirstOfMonth(newDueDate!.Value);
            if (month <= firstDueMonth)
                return firstDueMonth;

            var periodsLater = (MonthsBetween(firstDueMonth, month) + period - 1) / period;
            return firstDueMonth.AddMonths(periodsLater * period);
        }

        var warnings = new List<string>();
        var months = new List<RetargetMonth>();
        long balance = 0;
        long fundedThisPeriod = 0;
        DateOnly? periodDueMonth = null;
        foreach (var (month, monthCategory) in history)
        {
            if (month < restart)
            {
                months.Add(new RetargetMonth(month, RetargetMonthKind.Cleanup, monthCategory.Activity, monthCategory.Budgeted, -monthCategory.Activity, null, monthCategory.GoalUnderFunded));
                continue;
            }

            var dueMonth = DueMonth(month);
            if (dueMonth != periodDueMonth)
            {
                periodDueMonth = dueMonth;
                fundedThisPeriod = 0;
            }

            // "Set aside another" counts what's been assigned this period;
            // "Refill up to" counts what's available.
            var funded = category.GoalNeedsWholeAmount == false ? balance : fundedThisPeriod;
            var monthsLeft = MonthsBetween(month, dueMonth) + 1;
            var needed = Math.Max(0, CeilingToCents((decimal)(newTarget - funded) / monthsLeft));

            months.Add(new RetargetMonth(month, RetargetMonthKind.CatchUp, monthCategory.Activity, monthCategory.Budgeted, needed, dueMonth, monthCategory.GoalUnderFunded));
            fundedThisPeriod += needed;
            balance += needed + monthCategory.Activity;

            if (monthCategory.Activity != 0)
                warnings.Add($"{month:MMM yyyy} has {Money(monthCategory.Activity)} of activity after the payment. Check that {paid:MMM yyyy} is the right paid month.");

            // An overspent cash balance resets to zero at the end of the month.
            if (balance < 0 && month < currentMonth)
            {
                warnings.Add($"{month:MMM yyyy} ends overspent by {Money(-balance)}.");
                balance = 0;
            }
        }

        var startsInRestartMonth = category.GoalCreationMonth is { } created && FirstOfMonth(created) == restart;
        var targetAction = !startsInRestartMonth
            ? RetargetTargetAction.Delete
            : category.GoalTarget == newTarget ? RetargetTargetAction.None : RetargetTargetAction.UpdateAmount;

        if (restart > currentMonth)
            warnings.Add($"It was paid this month, so the new target starts in {restart:MMMM yyyy} and nothing is assigned for it yet.");

        foreach (var futureMonth in planDetail.Months!.Where(m => !m.Deleted && m.Month > currentMonth))
        {
            var assigned = futureMonth.Categories?.FirstOrDefault(c => c.Id == category.Id)?.Budgeted ?? 0;
            if (assigned != 0)
                warnings.Add($"{futureMonth.Month:MMM yyyy} already has {Money(assigned)} assigned, which this doesn't change.");
        }

        // Once the target is in place, YNAB's own numbers confirm the catch-up.
        if (targetAction == RetargetTargetAction.None)
        {
            foreach (var month in months.Where(m => m.Kind == RetargetMonthKind.CatchUp && !m.IsChanged && m.UnderFunded is > 0))
                warnings.Add($"YNAB still shows {Money(month.UnderFunded!.Value)} underfunded in {month.Month:MMM yyyy}.");
        }

        var plan = new RetargetPlan(
            PlanId: planDetail.Id,
            Category: category,
            CurrentMonth: currentMonth,
            PaidMonth: paid,
            IsPaidMonthDetected: paidMonth == null,
            RestartMonth: restart,
            NewTarget: newTarget,
            TargetSettings: DescribeTarget(category.GoalTarget.Value, period, nextDueDate, category.GoalDay, category.GoalNeedsWholeAmount),
            NewTargetSettings: DescribeTarget(newTarget, period, newDueDate, category.GoalDay, category.GoalNeedsWholeAmount),
            TargetAction: targetAction,
            Months: months,
            NewAvailable: balance,
            ReadyToAssign: planDetail.Months!.FirstOrDefault(m => m.Month == currentMonth)?.ToBeBudgeted ?? 0,
            Warnings: []);

        if (plan.NewReadyToAssign < 0)
            warnings.Add($"Ready to Assign would go down to {Money(plan.NewReadyToAssign)}.");

        // YNAB allows 200 requests an hour per access token.
        if (plan.ApiCallCount > 190)
            warnings.Add($"This needs {plan.ApiCallCount} API calls and YNAB allows 200 an hour. If it stops partway, run it again later to finish.");

        return plan with { Warnings = warnings };
    }

    /// <summary>
    /// Makes the changes in a plan: updates each changed month's assigned amount
    /// in order, then updates or deletes the target. Months that already match
    /// aren't touched, so building and applying a new plan picks up where a
    /// failed run stopped.
    /// </summary>
    /// <param name="plan">The plan from <see cref="BuildPlanAsync"/></param>
    /// <param name="monthUpdated">Called after each month is updated</param>
    /// <returns>Problems with the target after its amount was updated; empty if none</returns>
    public async Task<IReadOnlyList<string>> ApplyAsync(RetargetPlan plan, Action<RetargetMonth>? monthUpdated = null)
    {
        var planId = plan.PlanId.ToString();
        var categoryId = plan.Category.Id.ToString();

        foreach (var month in plan.Changes)
        {
            var body = new PatchMonthCategoryWrapper { Category = new SaveMonthCategory { Budgeted = month.NewAssigned } };
            await _ynabService.Client.UpdateMonthCategoryAsync(planId, month.Month, categoryId, body, CancellationToken.None).ConfigureAwait(false);
            monthUpdated?.Invoke(month);
        }

        switch (plan.TargetAction)
        {
            case RetargetTargetAction.UpdateAmount:
                var updateBody = new PatchCategoryWrapper { Category = new SaveCategory { GoalTarget = plan.NewTarget } };
                var response = await _ynabService.Client.UpdateCategoryAsync(planId, categoryId, updateBody, CancellationToken.None).ConfigureAwait(false);
                return CheckUpdatedTarget(plan, response.Category);

            case RetargetTargetAction.Delete:
                // The client leaves null properties out of the request, so the
                // null that removes the target goes in as extension data.
                var deleteBody = new PatchCategoryWrapper
                {
                    Category = new SaveCategory { AdditionalProperties = new Dictionary<string, object?> { ["goal_target"] = null } }
                };
                await _ynabService.Client.UpdateCategoryAsync(planId, categoryId, deleteBody, CancellationToken.None).ConfigureAwait(false);
                break;
        }

        return [];
    }

    /// <summary>
    /// Confirms that changing the amount left the rest of the target alone,
    /// most importantly the month it starts in.
    /// </summary>
    private static string[] CheckUpdatedTarget(RetargetPlan plan, Category? updated)
    {
        if (updated == null)
            return [];

        var before = plan.Category;
        var problems = new List<string>();
        if (updated.GoalTarget != plan.NewTarget)
            problems.Add($"its amount is {Money(updated.GoalTarget ?? 0)}");
        if (updated.GoalCreationMonth != before.GoalCreationMonth)
            problems.Add($"it now starts in {updated.GoalCreationMonth:MMMM yyyy}");
        if (updated.GoalCadence != before.GoalCadence || updated.GoalCadenceFrequency != before.GoalCadenceFrequency)
            problems.Add("how often it repeats changed");
        if (updated.GoalTargetMonth != before.GoalTargetMonth || updated.GoalDay != before.GoalDay)
            problems.Add("its due date changed");
        if (updated.GoalNeedsWholeAmount != before.GoalNeedsWholeAmount)
            problems.Add("it switched between 'set aside another' and 'refill up to'");

        return problems.Count == 0
            ? []
            : [$"YNAB changed more than the amount: {string.Join("; ", problems)}. Recreate the target in {plan.RestartMonth:MMMM yyyy}: {plan.NewTargetSettings}."];
    }

    /// <summary>
    /// The number of months between due dates, or null for weekly and one-time
    /// targets.
    /// </summary>
    /// <remarks>
    /// For cadences 0, 1, 2, and 13 the due date repeats every cadence times
    /// frequency, where 0 = none, 1 = monthly, 2 = weekly, and 13 = yearly. For
    /// 3-12 and 14 the frequency is ignored: 3 = every 2 months through
    /// 12 = every 11 months, and 14 = every 2 years.
    /// </remarks>
    private static int? PeriodInMonths(int? cadence, int? frequency) => cadence switch
    {
        1 => frequency ?? 1,
        >= 3 and <= 12 => cadence - 1,
        13 => 12 * (frequency ?? 1),
        14 => 24,
        _ => null
    };

    /// <summary>
    /// Describes a target the way it's entered in YNAB, e.g. "$240.00 yearly,
    /// next due Mar 15, 2027, set aside another".
    /// </summary>
    private static string DescribeTarget(long target, int period, DateOnly? dueDate, int? goalDay, bool? needsWholeAmount)
    {
        var repeats = period switch
        {
            1 => "monthly",
            12 => "yearly",
            _ when period % 12 == 0 => $"every {period / 12} years",
            _ => $"every {period} months"
        };
        var due = period > 1
            ? $"next due {dueDate:MMM d, yyyy}"
            : goalDay == null ? "due on the last day of the month" : $"due on day {goalDay}";
        var mode = needsWholeAmount == false ? "refill up to" : "set aside another";

        return $"{Money(target)} {repeats}, {due}, {mode}";
    }

    private static string Money(long milliunits) =>
        milliunits < 0 ? $"-${(-milliunits).FromMilliunits():N2}" : $"${milliunits.FromMilliunits():N2}";

    private static long CeilingToCents(decimal milliunits) =>
        (long)Math.Ceiling(milliunits / CentInMilliunits) * CentInMilliunits;

    private static DateOnly FirstOfMonth(DateOnly date) => new(date.Year, date.Month, 1);

    private static int MonthsBetween(DateOnly from, DateOnly to) => (to.Year - from.Year) * 12 + to.Month - from.Month;
}
