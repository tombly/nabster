using System.Text.RegularExpressions;
using Nabster.Reporting.Reports.Spend.Models;
using Nabster.Reporting.Services;
using Ynab.Api.Client;
using Ynab.Api.Client.Extensions;
using Ynab.Api.Client.Models;

namespace Nabster.Reporting.Reports.Spend;

/// <summary>
/// Generates a monthly spend report for one or more categories that groups and
/// totals each category's transactions based on prefixes in their memo text.
/// </summary>
public partial class SpendReport(IEnumerable<IYnabService> _ynabServices)
{
    /// <summary>
    /// Builds the spend report for the given categories and month.
    /// </summary>
    /// <param name="budgetName">Optional budget name; defaults to the last-used budget</param>
    /// <param name="categoryNames">The categories to include, in the order they appear in the report</param>
    /// <param name="month">The year and month to report on, e.g. 2025-08</param>
    /// <param name="isDemo">If true, the report is generated from mock data</param>
    /// <returns>The report model with one entry per category</returns>
    public async Task<SpendReportModel> Build(string? budgetName, string[] categoryNames, string month, bool isDemo)
    {
        if (categoryNames.Length == 0)
            throw new ArgumentException("At least one category name is required.", nameof(categoryNames));

        var ynabService = _ynabServices.Single(s => s.IsDemo == isDemo)!;
        
        var budgetDetail = await ynabService.Client.GetPlanDetailAsync(budgetName);

        var categories = categoryNames
            .Distinct(StringComparer.InvariantCultureIgnoreCase)
            .Select(name => budgetDetail.Categories!.FirstOrDefault(c => c.Name.Equals(name, StringComparison.InvariantCultureIgnoreCase))
                ?? throw new InvalidOperationException($"Category '{name}' was not found."))
            .ToArray();

        // Get all the transactions for the month.
        var startOfMonth = new DateOnly(DateTime.Parse(month).Year, DateTime.Parse(month).Month, 1);
        var transactions = (await ynabService.Client.GetTransactionsAsync(budgetDetail.Id.ToString(), startOfMonth)).Transactions;

        // Flatten subtransactions into the main transaction list.
        var allTransactions = new List<TransactionDetail>();
        foreach (var transaction in transactions)
        {
            allTransactions.Add(transaction);
            if (transaction.Subtransactions != null && transaction.Subtransactions.Any())
            {
                foreach (var sub in transaction.Subtransactions)
                {
                    // Create a new TransactionDetail for the subtransaction, inheriting from the parent.
                    var subDetail = new TransactionDetail
                    {
                        Id = sub.Id,
                        Date = transaction.Date,
                        Amount = sub.Amount,
                        Memo = sub.Memo ?? transaction.Memo,
                        Cleared = transaction.Cleared,
                        Approved = transaction.Approved,
                        Deleted = transaction.Deleted,
                        PayeeName = transaction.PayeeName,
                        CategoryId = sub.CategoryId ?? transaction.CategoryId,
                        AccountId = transaction.AccountId,
                        AccountName = transaction.AccountName,
                        Subtransactions = new List<SubTransaction>() // subtransactions of subtransactions are not supported
                    };
                    allTransactions.Add(subDetail);
                }
            }
        }

        var monthTransactions = allTransactions
            .Where(t => t.Date.Month == DateTime.Parse(month).Month)
            .Select(t => t with { Memo = t.Memo ?? string.Empty, PayeeName = t.PayeeName ?? string.Empty })
            .ToArray();

        var model = new SpendReportModel
        {
            BudgetName = budgetDetail.Name,
            MonthName = DateTime.Parse(month).ToString("MMMM yyyy"),
            Categories = categories.Select(c => BuildCategory(c.Name, monthTransactions.Where(t => t.CategoryId == c.Id))).ToList()
        };

        return model;
    }

    /// <summary>
    /// Groups a category's transactions by their memo text prefix.
    /// </summary>
    private static SpendCategoryModel BuildCategory(string categoryName, IEnumerable<TransactionDetail> transactions)
    {
        return new SpendCategoryModel
        {
            CategoryName = categoryName,
            Groups = transactions.GroupBy(t => ExtractMemoPrefix(t.Memo!)).Select(g => new SpendGroupModel
            {
                MemoPrefix = g.Key,
                Transactions = g.Select(t => new SpendTransactionModel
                {
                    Description = BuildDescription(g.Key, t),
                    Date = new DateTimeOffset(t.Date.ToDateTime(TimeOnly.MinValue)),
                    Amount = t.Amount.FromMilliunits()
                }).OrderBy(t => t.Description).ToList()
            }).ToList()
        };
    }

    /// <summary>
    /// Extracts the memo prefix from the format 🅜[prefix]
    /// </summary>
    private static string ExtractMemoPrefix(string memo)
    {
        var match = MemoRegex().Match(memo);
        if (match.Success)
        {
            var content = match.Groups[1].Value;
            // Split on colon to get the prefix
            var parts = content.Split(':', 2);
            return parts[0];
        }
        
        // Fallback to old format (split on colon)
        return memo.Split(':')[0];
    }
    
    private static string BuildDescription(string memoPrefix, TransactionDetail transaction)
    {
        var payee = CleanPayee(transaction.PayeeName!);
        
        // Extract the detail part after the prefix
        var match = MemoRegex().Match(transaction.Memo!);
        string detail = string.Empty;
        
        if (match.Success)
        {
            var content = match.Groups[1].Value;
            var parts = content.Split(':', 2);
            detail = parts.Length > 1 ? parts[1].Trim() : string.Empty;
        }
        else
        {
            // Fallback to old format
            detail = transaction.Memo!.Replace(memoPrefix + ":", string.Empty);
        }
        
        return string.IsNullOrWhiteSpace(detail) ? payee : $"{payee} - {detail}";
    }

    private static string CleanPayee(string payee)
    {
        if (payee.Contains("amazon", StringComparison.InvariantCultureIgnoreCase)) return "Amazon";
        if (payee.Contains("kindle", StringComparison.InvariantCultureIgnoreCase)) return "Kindle";
        if (payee.Contains("microsoft", StringComparison.InvariantCultureIgnoreCase)) return "Microsoft";
        if (payee.Contains("nintendo", StringComparison.InvariantCultureIgnoreCase)) return "Nintendo";
        if (payee.Contains("apple", StringComparison.InvariantCultureIgnoreCase)) return "Apple";
        return payee;
    }
    
    [GeneratedRegex(@"🅜\[([^\]]+)\]")]
    private static partial Regex MemoRegex();
}