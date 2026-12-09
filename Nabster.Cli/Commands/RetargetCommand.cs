using System.CommandLine;
using System.Globalization;
using Nabster.Reporting.Services;
using Spectre.Console;
using Ynab.Api.Client.Extensions;

namespace Nabster.Cli.Commands;

internal sealed class RetargetCommand : Command
{
    public RetargetCommand(IAnsiConsole ansiConsole, RetargetService retargetService)
        : base("retarget", "Restart a repeating target at a new amount and clean up the category's history to match. Only shows the changes unless --execute is given.")
    {
        Options.Add(new Option<string>("--category-name") { Description = "The name of the category whose target changes.", Required = true });
        Options.Add(new Option<decimal>("--target") { Description = "The new target amount, e.g.: 240", Required = true });
        Options.Add(new Option<string>("--paid-month") { Description = "The month the bill was last paid, e.g.: 2026-10. Defaults to the latest month with spending." });
        Options.Add(new Option<string>("--budget-name") { Description = "The name of the budget." });
        Options.Add(new Option<bool>("--execute") { Description = "Make the changes in YNAB. Without this, nothing is changed." });

        SetAction(async parseResult =>
        {
            var categoryName = parseResult.GetValue<string>("--category-name");
            var target = parseResult.GetValue<decimal>("--target");
            var paidMonthText = parseResult.GetValue<string>("--paid-month");
            var budgetName = parseResult.GetValue<string>("--budget-name");
            var execute = parseResult.GetValue<bool>("--execute");

            DateOnly? paidMonth = null;
            if (paidMonthText != null)
            {
                if (!DateOnly.TryParseExact(paidMonthText, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                {
                    ansiConsole.MarkupLine("[red]Invalid paid month. Use YYYY-MM.[/]");
                    return 1;
                }
                paidMonth = parsed;
            }

            RetargetPlan plan;
            try
            {
                plan = await ansiConsole.Status().StartAsync("Reading the budget", _ =>
                    retargetService.BuildPlanAsync(budgetName, categoryName!, target, paidMonth, DateOnly.FromDateTime(DateTime.Now)));
            }
            catch (InvalidOperationException ex)
            {
                ansiConsole.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                return 1;
            }

            WritePlan(ansiConsole, plan);

            if (plan.ApiCallCount == 0)
            {
                ansiConsole.MarkupLine("[green]Nothing to change.[/]");
                return 0;
            }

            if (!execute)
            {
                ansiConsole.MarkupLine("[yellow]Dry run: nothing was changed. Run again with --execute to make these changes.[/]");
                return 0;
            }

            return await ExecutePlanAsync(ansiConsole, retargetService, plan);
        });
    }

    private static void WritePlan(IAnsiConsole console, RetargetPlan plan)
    {
        var category = plan.Category;
        console.WriteLine();
        console.MarkupLine($"[bold]{Markup.Escape(category.Name)}[/]");

        var paidSource = plan.IsPaidMonthDetected ? "latest month with spending" : "from --paid-month";
        var settings = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(3)).AddColumn();
        settings.AddRow("Target now", Markup.Escape($"{plan.TargetSettings}, starts {category.GoalCreationMonth:MMM yyyy}"));
        settings.AddRow("Last paid", Markup.Escape($"{plan.PaidMonth:MMM yyyy} ({paidSource})"));
        settings.AddRow("New target", Markup.Escape($"{plan.NewTargetSettings}, starts {plan.RestartMonth:MMM yyyy}"));
        console.Write(settings);

        // Show what changes, plus the payment and every catch-up month so the
        // new target's schedule is visible even where it already matches.
        var table = new Table()
            .Border(TableBorder.Simple)
            .AddColumn("Month")
            .AddColumn(new TableColumn("Activity").RightAligned())
            .AddColumn(new TableColumn("Assigned").RightAligned())
            .AddColumn(new TableColumn("New assigned").RightAligned())
            .AddColumn("");
        foreach (var month in plan.Months.Where(m => m.IsChanged || m.Kind == RetargetMonthKind.CatchUp || m.Month == plan.PaidMonth))
        {
            var note = month.Kind == RetargetMonthKind.CatchUp
                ? $"due {month.DueMonth:MMM yyyy}"
                : month.Month == plan.PaidMonth ? "paid" : month.Activity > 0 ? "inflow" : string.Empty;
            var newAssigned = month.IsChanged ? $"[bold]{Money(month.NewAssigned)}[/]" : $"[dim]{Money(month.NewAssigned)}[/]";
            table.AddRow(
                $"{month.Month:MMM yyyy}",
                Money(month.Activity),
                Money(month.Assigned),
                newAssigned,
                $"[dim]{note}[/]");
        }
        console.Write(table);

        var targetText = plan.TargetAction switch
        {
            RetargetTargetAction.UpdateAmount => $"Change the amount to {Money(plan.NewTarget)} (it already starts in {plan.RestartMonth:MMM yyyy})",
            RetargetTargetAction.Delete => $"Delete it, then recreate it in YNAB in {plan.RestartMonth:MMMM yyyy}",
            _ => "No change"
        };
        var summary = new Grid().AddColumn(new GridColumn().NoWrap().PadRight(3)).AddColumn();
        summary.AddRow("Months to change", $"{plan.Changes.Count}");
        summary.AddRow("Available", $"{Money(plan.Available)} → {Money(plan.NewAvailable)}");
        summary.AddRow("Ready to Assign", $"{Money(plan.ReadyToAssign)} → {Money(plan.NewReadyToAssign)}");
        summary.AddRow("Target", Markup.Escape(targetText));
        console.Write(summary);
        console.WriteLine();

        foreach (var warning in plan.Warnings)
            console.MarkupLine($"[yellow]! {Markup.Escape(warning)}[/]");
        if (plan.Warnings.Count > 0)
            console.WriteLine();
    }

    private static async Task<int> ExecutePlanAsync(IAnsiConsole console, RetargetService retargetService, RetargetPlan plan)
    {
        var updated = 0;
        IReadOnlyList<string> problems;
        try
        {
            problems = await retargetService.ApplyAsync(plan, month =>
            {
                updated++;
                console.MarkupLine($"Assigned {Money(month.NewAssigned)} in {month.Month:MMM yyyy}");
            });
        }
        catch (Exception ex)
        {
            var step = updated < plan.Changes.Count
                ? $"after {updated} of {plan.Changes.Count} months"
                : "updating the target";
            console.MarkupLine($"[red]Stopped {step}: {Markup.Escape(ex.Message)}[/]");
            console.MarkupLine("Run the command again to finish. It only changes what still differs.");
            return 1;
        }

        switch (plan.TargetAction)
        {
            case RetargetTargetAction.UpdateAmount:
                console.MarkupLine($"Changed the target to {Money(plan.NewTarget)}");
                break;
            case RetargetTargetAction.Delete:
                console.MarkupLine("Deleted the target");
                break;
        }

        foreach (var problem in problems)
            console.MarkupLine($"[red]{Markup.Escape(problem)}[/]");

        console.WriteLine();
        if (plan.TargetAction == RetargetTargetAction.Delete)
        {
            console.MarkupLine($"[bold]Now recreate the target in YNAB.[/] Go to [bold]{plan.RestartMonth:MMMM yyyy}[/], open [bold]{Markup.Escape(plan.Category.Name)}[/], and create a 'Needed for spending' target:");
            console.MarkupLine($"  [bold]{Markup.Escape(plan.NewTargetSettings)}[/]");
            console.MarkupLine("Then run this command again without --execute to check it. It should find nothing to change.");
        }
        else
        {
            console.MarkupLine("[green]Done.[/]");
        }

        return problems.Count == 0 ? 0 : 1;
    }

    private static string Money(long milliunits) =>
        milliunits < 0 ? $"-${(-milliunits).FromMilliunits():N2}" : $"${milliunits.FromMilliunits():N2}";
}
